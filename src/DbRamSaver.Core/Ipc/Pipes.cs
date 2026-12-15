using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DbRamSaver.Core
{
    /// <summary>Named pipe server speaking one JSON message per line.</summary>
    public sealed class PipeServer : IDisposable
    {
        private const int MaxConnections = 32;
        private const int MaxCommandLength = 4096;
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        private readonly string _name;
        private readonly Action<Command> _onCommand;
        private readonly Func<StatusChanged> _snapshot;
        private readonly ILog _log;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly List<Connection> _connections = new List<Connection>();

        public PipeServer(string name, Func<StatusChanged> snapshot, Action<Command> onCommand, ILog log)
        {
            _name = name;
            _snapshot = snapshot;
            _onCommand = onCommand;
            _log = log;
        }

        public void Start() => Task.Run(AcceptLoop);

        public void Broadcast(ServerMessage message)
        {
            Connection[] targets;
            lock (_connections) targets = _connections.ToArray();
            foreach (var c in targets) c.Send(message);
        }

        private static PipeSecurity CreateSecurity()
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
            // The account hosting the pipe must be able to create further instances of it.
            using (var me = WindowsIdentity.GetCurrent())
                security.AddAccessRule(new PipeAccessRule(me.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            return security;
        }

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                NamedPipeServerStream pipe = null;
                try
                {
                    int count;
                    lock (_connections) count = _connections.Count;
                    if (count >= MaxConnections)
                    {
                        await Task.Delay(500, _cts.Token).ConfigureAwait(false);
                        continue;
                    }

                    pipe = new NamedPipeServerStream(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, CreateSecurity());
                    using (_cts.Token.Register(pipe.Dispose))
                        await Task.Factory.FromAsync(pipe.BeginWaitForConnection, pipe.EndWaitForConnection, null).ConfigureAwait(false);

                    var connection = new Connection(pipe);
                    pipe = null;
                    lock (_connections) _connections.Add(connection);
                    var ignored = Task.Run(() => Serve(connection));
                }
                catch (Exception ex)
                {
                    pipe?.Dispose();
                    if (_cts.IsCancellationRequested) return;
                    _log.Error("Pipe accept failed", ex);
                    await Task.Delay(1000).ConfigureAwait(false);
                }
            }
        }

        private async Task Serve(Connection connection)
        {
            try
            {
                connection.Send(new ServerMessage { Status = _snapshot() });
                var buffer = new byte[512];
                var line = new MemoryStream();
                while (true)
                {
                    var read = await connection.Pipe.ReadAsync(buffer, 0, buffer.Length, _cts.Token).ConfigureAwait(false);
                    if (read == 0) return;
                    for (var i = 0; i < read; i++)
                    {
                        if (buffer[i] != (byte)'\n')
                        {
                            if (line.Length >= MaxCommandLength) return;
                            line.WriteByte(buffer[i]);
                            continue;
                        }
                        var text = Utf8.GetString(line.ToArray()).Trim();
                        line.SetLength(0);
                        if (text.Length == 0) continue;
                        Command command;
                        try { command = Json.Deserialize<Command>(text); }
                        catch (System.Runtime.Serialization.SerializationException) { return; }
                        if (command != null) _onCommand(command);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is OperationCanceledException) { }
            finally
            {
                lock (_connections) _connections.Remove(connection);
                connection.Pipe.Dispose();
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            lock (_connections)
            {
                foreach (var c in _connections.ToList()) c.Pipe.Dispose();
                _connections.Clear();
            }
        }

        private sealed class Connection
        {
            public readonly NamedPipeServerStream Pipe;
            private Task _tail = Task.CompletedTask;
            public Connection(NamedPipeServerStream pipe) => Pipe = pipe;

            // Writes are chained so messages never interleave and a slow reader never blocks the caller.
            public void Send(ServerMessage message)
            {
                var bytes = Utf8.GetBytes(Json.Serialize(message) + "\n");
                lock (this)
                {
                    _tail = _tail.ContinueWith(async _ =>
                    {
                        try { await Pipe.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException) { }
                    }, TaskScheduler.Default).Unwrap();
                }
            }
        }
    }

    /// <summary>Client side of the pipe, used by the status window and by the `status` command.</summary>
    public sealed class PipeClient : IDisposable
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false);
        private readonly NamedPipeClientStream _pipe;
        private readonly StreamReader _reader;
        private readonly object _writeLock = new object();

        private PipeClient(NamedPipeClientStream pipe)
        {
            _pipe = pipe;
            _reader = new StreamReader(pipe, Utf8, false, 4096, leaveOpen: true);
        }

        public static PipeClient Connect(string name, TimeSpan timeout)
        {
            var pipe = new NamedPipeClientStream(".", name, PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes | PipeAccessRights.WriteAttributes | PipeAccessRights.Synchronize,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
            try { pipe.Connect((int)timeout.TotalMilliseconds); }
            catch { pipe.Dispose(); throw; }
            return new PipeClient(pipe);
        }

        /// <summary>Next message from the service, or null when the connection is closed.</summary>
        public async Task<ServerMessage> ReadAsync()
        {
            var line = await _reader.ReadLineAsync().ConfigureAwait(false);
            return line == null ? null : Json.Deserialize<ServerMessage>(line);
        }

        public void Send(Command command)
        {
            var bytes = Utf8.GetBytes(Json.Serialize(command) + "\n");
            lock (_writeLock) _pipe.Write(bytes, 0, bytes.Length);
        }

        public void Dispose() => _pipe.Dispose();
    }
}
