using System;
using System.Collections.Generic;

namespace DbRamSaver.Core
{
    public enum GroupState
    {
        Stopped,
        Starting,
        Ready,
        Grace,
        Stopping,
        Error,
        Hold,
        External
    }

    public enum Effect
    {
        Start,
        Stop,
        TakeOver,
        ReleaseOwnership
    }

    /// <summary>What the service control manager and state.json currently say about a group.</summary>
    public struct Observation
    {
        /// <summary>At least one database engine / listener service of the group is not stopped.</summary>
        public bool AnyRunning;
        /// <summary>Every always-started service of the group is running.</summary>
        public bool AllRunning;
        /// <summary>At least one service that we started ourselves is not stopped.</summary>
        public bool OwnedRunning;
    }

    /// <summary>
    /// Lifecycle of one database group. Pure and single-threaded: callers feed it events
    /// and execute the effects it returns, then report back with StartFinished / StopFinished.
    /// </summary>
    public sealed class GroupStateMachine
    {
        public const int MaxAttempts = 2;
        private static readonly Effect[] None = new Effect[0];

        private readonly IClock _clock;
        private int _attempt;
        private bool _stopPending;
        private bool _restartPending;
        private bool _hold;
        private bool _manual;
        private bool _startFailed;

        public GroupStateMachine(IClock clock, TimeSpan grace)
        {
            _clock = clock;
            Grace = grace;
        }

        public TimeSpan Grace { get; set; }
        public GroupState State { get; private set; } = GroupState.Stopped;
        public int Clients { get; private set; }
        public bool Paused { get; private set; }
        public bool Hold => _hold;
        public bool Verified { get; private set; } = true;
        public string Error { get; private set; }
        public DateTime? GraceDeadline { get; private set; }
        public bool Busy => State == GroupState.Starting || State == GroupState.Stopping;

        public IReadOnlyList<Effect> SetClients(int count)
        {
            var before = Clients;
            Clients = count;

            if (before == 0 && count > 0)
            {
                switch (State)
                {
                    case GroupState.Grace:
                        Enter(GroupState.Ready);
                        return None;
                    case GroupState.Stopping:
                        if (!Paused) _restartPending = true;
                        return None;
                    case GroupState.Stopped:
                    case GroupState.Error:
                        return Paused ? None : BeginStart();
                    default:
                        return None;
                }
            }

            if (before > 0 && count == 0)
            {
                if (State == GroupState.Stopping && !_hold) _restartPending = false;
                if (State == GroupState.Ready && !Paused) EnterGrace();
            }
            return None;
        }

        public IReadOnlyList<Effect> Tick()
        {
            if (State == GroupState.Grace && !Paused && Clients == 0 && _clock.UtcNow >= GraceDeadline)
                return BeginStop();
            // A failed start can leave some of our services running (e.g. one instance of two).
            if (State == GroupState.Error && !Paused && Clients == 0 && _clock.UtcNow >= GraceDeadline)
                return BeginStop();
            return None;
        }

        public IReadOnlyList<Effect> StartFinished(bool success, bool verified, bool ownsAny, string error)
        {
            if (State != GroupState.Starting) return None;

            if (!success)
            {
                if (_stopPending) return BeginStop();
                if (_attempt < MaxAttempts)
                {
                    _attempt++;
                    return new[] { Effect.Start };
                }
                _hold = false;
                Enter(GroupState.Error);
                Error = error;
                _startFailed = true;
                return None;
            }

            Verified = verified;
            if (_stopPending) return BeginStop();
            if (!ownsAny)
            {
                // Somebody else started everything before we got to it.
                _hold = false;
                Enter(GroupState.External);
            }
            else if (_hold) Enter(GroupState.Hold);
            else Enter(GroupState.Ready);

            // Clients may have come and gone while we were starting.
            if (State == GroupState.Ready && Clients == 0 && !Paused && !_manual) EnterGrace();
            return None;
        }

        public IReadOnlyList<Effect> StopFinished(bool success, string error)
        {
            if (State != GroupState.Stopping) return None;

            if (!success)
            {
                if (_attempt < MaxAttempts)
                {
                    _attempt++;
                    return new[] { Effect.Stop };
                }
                _restartPending = false;
                Enter(GroupState.Error);
                Error = error;
                return None;
            }

            var restart = _restartPending && (_hold || (Clients > 0 && !Paused));
            Enter(GroupState.Stopped);
            return restart ? BeginStart() : None;
        }

        public IReadOnlyList<Effect> StartNow()
        {
            switch (State)
            {
                case GroupState.Stopped:
                case GroupState.Error:
                    // Retrying a failed start is not a request to keep the database up without a client.
                    var manual = State == GroupState.Stopped && Clients == 0;
                    var effects = BeginStart();
                    _manual = manual;
                    return effects;
                case GroupState.Stopping:
                    _restartPending = true;
                    return None;
                case GroupState.Starting:
                    _stopPending = false;
                    return None;
                case GroupState.Grace:
                    Enter(GroupState.Ready);
                    return None;
                default:
                    return None;
            }
        }

        public IReadOnlyList<Effect> StopNow()
        {
            _hold = false;
            switch (State)
            {
                case GroupState.Ready:
                case GroupState.Grace:
                case GroupState.Hold:
                case GroupState.Error:
                    return BeginStop();
                case GroupState.Starting:
                    _stopPending = true;
                    return None;
                case GroupState.Stopping:
                    _restartPending = false;
                    return None;
                default:
                    return None;
            }
        }

        public IReadOnlyList<Effect> SetHold(bool hold)
        {
            if (hold)
            {
                switch (State)
                {
                    case GroupState.Ready:
                    case GroupState.Grace:
                        _hold = true;
                        Enter(GroupState.Hold);
                        return None;
                    case GroupState.Stopped:
                    case GroupState.Error:
                        _hold = true;
                        return BeginStart();
                    case GroupState.Starting:
                        _hold = true;
                        _stopPending = false;
                        return None;
                    case GroupState.Stopping:
                        _hold = true;
                        _restartPending = true;
                        return None;
                    default:
                        return None;
                }
            }

            _hold = false;
            if (State == GroupState.Hold)
            {
                Enter(GroupState.Ready);
                if (Clients == 0 && !Paused) EnterGrace();
            }
            return None;
        }

        public IReadOnlyList<Effect> SetPaused(bool paused)
        {
            if (Paused == paused) return None;
            Paused = paused;
            if (paused)
            {
                if (State == GroupState.Grace) Enter(GroupState.Ready);
                if (State == GroupState.Stopping && !_hold) _restartPending = false;
                return None;
            }

            if (State == GroupState.Ready && Clients == 0) EnterGrace();
            else if (State == GroupState.Stopped && Clients > 0) return BeginStart();
            return None;
        }

        public IReadOnlyList<Effect> TakeOver()
        {
            if (State != GroupState.External) return None;
            Verified = true;
            Enter(GroupState.Ready);
            if (Clients == 0 && !Paused) EnterGrace();
            return new[] { Effect.TakeOver };
        }

        /// <summary>Periodic look at the real service states, to notice changes made by other people or tools.</summary>
        public IReadOnlyList<Effect> Observe(Observation o)
        {
            switch (State)
            {
                case GroupState.Stopped:
                    if (o.OwnedRunning)
                    {
                        Enter(GroupState.Ready);
                        if (Clients == 0 && !Paused) EnterGrace();
                    }
                    else if (o.AnyRunning) Enter(GroupState.External);
                    return None;

                case GroupState.External:
                    if (!o.AnyRunning) Enter(GroupState.Stopped);
                    return None;

                case GroupState.Ready:
                case GroupState.Grace:
                case GroupState.Hold:
                    if (o.OwnedRunning) return None;
                    // Our services were stopped from outside; they are no longer ours.
                    _hold = false;
                    Enter(o.AnyRunning ? GroupState.External : GroupState.Stopped);
                    return new[] { Effect.ReleaseOwnership };

                case GroupState.Error:
                    if (o.OwnedRunning)
                    {
                        // Only after a failed start: a failed stop would just fail again every few minutes.
                        if (!_startFailed || Clients > 0 || Paused) GraceDeadline = null;
                        else if (GraceDeadline == null) GraceDeadline = _clock.UtcNow + Grace;
                        return None;
                    }
                    if (o.AnyRunning)
                    {
                        Enter(GroupState.External);
                        return new[] { Effect.ReleaseOwnership };
                    }
                    return None;

                default:
                    return None;
            }
        }

        /// <summary>
        /// Re-derives the state from reality. Used when the service process starts, after resume
        /// from sleep or Fast Startup, and at logon; timers from before are not trusted.
        /// </summary>
        public IReadOnlyList<Effect> Reconcile(int clients, Observation o, bool hold, bool paused)
        {
            if (Busy)
            {
                Clients = clients;
                return None;
            }

            Clients = clients;
            Paused = paused;
            _hold = false;

            if (o.OwnedRunning)
            {
                if (hold)
                {
                    _hold = true;
                    Enter(GroupState.Hold);
                }
                else
                {
                    Enter(GroupState.Ready);
                    if (clients == 0 && !paused) EnterGrace();
                }
                // An instance may still be missing while a client is open.
                if (!o.AllRunning && clients > 0 && !paused) return BeginStart();
                return None;
            }

            if (o.AnyRunning)
            {
                Enter(GroupState.External);
                return new[] { Effect.ReleaseOwnership };
            }

            Enter(GroupState.Stopped);
            if (clients > 0 && !paused) return BeginStart();
            return new[] { Effect.ReleaseOwnership };
        }

        private IReadOnlyList<Effect> BeginStart()
        {
            Enter(GroupState.Starting);
            _attempt = 1;
            _stopPending = false;
            _restartPending = false;
            _manual = false;
            Verified = true;
            return new[] { Effect.Start };
        }

        private IReadOnlyList<Effect> BeginStop()
        {
            Enter(GroupState.Stopping);
            _attempt = 1;
            _stopPending = false;
            _restartPending = false;
            return new[] { Effect.Stop };
        }

        private void EnterGrace()
        {
            Enter(GroupState.Grace);
            GraceDeadline = _clock.UtcNow + Grace;
        }

        private void Enter(GroupState state)
        {
            State = state;
            GraceDeadline = null;
            Error = null;
            _startFailed = false;
        }
    }
}
