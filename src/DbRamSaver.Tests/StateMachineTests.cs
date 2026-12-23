using System;
using System.Collections.Generic;
using System.Linq;
using DbRamSaver.Core;
using Xunit;

namespace DbRamSaver.Tests
{
    public class StateMachineTests
    {
        private readonly FakeClock _clock = new FakeClock();
        private readonly GroupStateMachine _m;

        public StateMachineTests() => _m = new GroupStateMachine(_clock, TimeSpan.FromMinutes(3));

        private static void Is(IReadOnlyList<Effect> actual, params Effect[] expected) => Assert.Equal(expected, actual);
        private static Observation Owned => new Observation { AnyRunning = true, AllRunning = true, OwnedRunning = true };
        private static Observation Foreign => new Observation { AnyRunning = true, AllRunning = true };
        private static Observation Down => new Observation();

        private void Ready()
        {
            _m.SetClients(1);
            _m.StartFinished(true, true, ownsAny: true, error: null);
        }

        private void Stopping()
        {
            Ready();
            _m.SetClients(0);
            _clock.Advance(TimeSpan.FromMinutes(3));
            Is(_m.Tick(), Effect.Stop);
        }

        [Fact]
        public void Opening_a_client_starts_the_group()
        {
            Is(_m.SetClients(1), Effect.Start);
            Assert.Equal(GroupState.Starting, _m.State);
            _m.StartFinished(true, true, true, null);
            Assert.Equal(GroupState.Ready, _m.State);
            Assert.True(_m.Verified);
        }

        [Fact]
        public void Readiness_timeout_is_ready_but_unverified()
        {
            _m.SetClients(1);
            _m.StartFinished(true, verified: false, ownsAny: true, error: null);
            Assert.Equal(GroupState.Ready, _m.State);
            Assert.False(_m.Verified);
        }

        [Fact]
        public void Closing_the_last_client_waits_for_the_grace_period_then_stops()
        {
            Ready();
            _m.SetClients(0);
            Assert.Equal(GroupState.Grace, _m.State);
            _clock.Advance(TimeSpan.FromSeconds(179));
            Is(_m.Tick());
            _clock.Advance(TimeSpan.FromSeconds(1));
            Is(_m.Tick(), Effect.Stop);
            _m.StopFinished(true, null);
            Assert.Equal(GroupState.Stopped, _m.State);
        }

        [Fact]
        public void Zero_grace_stops_on_the_next_tick()
        {
            _m.Grace = TimeSpan.Zero;
            Ready();
            _m.SetClients(0);
            Is(_m.Tick(), Effect.Stop);
        }

        [Fact]
        public void Reopening_within_grace_cancels_the_stop()
        {
            Ready();
            _m.SetClients(0);
            _clock.Advance(TimeSpan.FromMinutes(2));
            Is(_m.SetClients(1));
            Assert.Equal(GroupState.Ready, _m.State);
            _clock.Advance(TimeSpan.FromHours(1));
            Is(_m.Tick());
        }

        [Fact]
        public void Grace_restarts_from_zero_after_a_reopen()
        {
            Ready();
            _m.SetClients(0);
            _clock.Advance(TimeSpan.FromMinutes(2));
            _m.SetClients(1);
            _m.SetClients(0);
            _clock.Advance(TimeSpan.FromMinutes(2));
            Is(_m.Tick());
        }

        [Fact]
        public void Opening_while_stopping_restarts_after_the_stop_completes()
        {
            Stopping();
            Is(_m.SetClients(1));
            Is(_m.StopFinished(true, null), Effect.Start);
            Assert.Equal(GroupState.Starting, _m.State);
        }

        [Fact]
        public void Opening_and_closing_again_while_stopping_does_not_restart()
        {
            Stopping();
            _m.SetClients(1);
            _m.SetClients(0);
            Is(_m.StopFinished(true, null));
            Assert.Equal(GroupState.Stopped, _m.State);
        }

        [Fact]
        public void Client_closed_during_startup_leads_to_grace()
        {
            _m.SetClients(1);
            _m.SetClients(0);
            _m.StartFinished(true, true, true, null);
            Assert.Equal(GroupState.Grace, _m.State);
        }

        [Fact]
        public void Second_client_does_not_trigger_anything_and_keeps_group_up()
        {
            Ready();
            Is(_m.SetClients(2));
            Is(_m.SetClients(1));
            Assert.Equal(GroupState.Ready, _m.State);
            _m.SetClients(0);
            Assert.Equal(GroupState.Grace, _m.State);
        }

        [Fact]
        public void Start_is_retried_once_then_goes_to_error()
        {
            _m.SetClients(1);
            Is(_m.StartFinished(false, false, true, "first"), Effect.Start);
            Is(_m.StartFinished(false, false, true, "second"));
            Assert.Equal(GroupState.Error, _m.State);
            Assert.Equal("second", _m.Error);
            _clock.Advance(TimeSpan.FromHours(1));
            Is(_m.Tick());
            Is(_m.SetClients(2));
            Is(_m.Observe(Down));
        }

        [Fact]
        public void Error_can_be_retried_manually()
        {
            _m.SetClients(1);
            _m.StartFinished(false, false, true, "a");
            _m.StartFinished(false, false, true, "b");
            Is(_m.StartNow(), Effect.Start);
            Assert.Null(_m.Error);
        }

        [Fact]
        public void Retrying_from_error_with_a_client_enters_grace_if_client_closes_during_start()
        {
            _m.SetClients(1);
            _m.StartFinished(false, false, true, "a");
            _m.StartFinished(false, false, true, "b");
            Is(_m.StartNow(), Effect.Start);
            _m.SetClients(0);
            _m.StartFinished(true, true, true, null);
            Assert.Equal(GroupState.Grace, _m.State);
        }

        private void StartFailedWithSomethingRunning()
        {
            _m.SetClients(1);
            _m.StartFinished(false, false, true, "a");
            _m.StartFinished(false, false, true, "b");
        }

        [Fact]
        public void Services_left_running_by_a_failed_start_are_stopped_after_the_client_closes()
        {
            StartFailedWithSomethingRunning();
            _clock.Advance(TimeSpan.FromHours(1));
            Is(_m.Observe(Owned));
            Is(_m.Tick());

            _m.SetClients(0);
            Is(_m.Observe(Owned));
            Assert.Equal(GroupState.Error, _m.State);
            Assert.Equal("b", _m.Error);
            _clock.Advance(TimeSpan.FromSeconds(179));
            Is(_m.Observe(Owned));
            Is(_m.Tick());
            _clock.Advance(TimeSpan.FromSeconds(1));
            Is(_m.Tick(), Effect.Stop);
        }

        [Fact]
        public void Pausing_after_a_failed_start_cancels_the_pending_stop()
        {
            StartFailedWithSomethingRunning();
            _m.SetClients(0);
            _m.Observe(Owned);
            _m.SetPaused(true);
            _clock.Advance(TimeSpan.FromHours(1));
            Is(_m.Tick());
            _m.Observe(Owned);
            _m.SetPaused(false);
            Is(_m.Tick());
        }

        [Fact]
        public void Failed_stop_is_not_repeated_forever()
        {
            Stopping();
            _m.StopFinished(false, "x");
            _m.StopFinished(false, "y");
            Is(_m.Observe(Owned));
            _clock.Advance(TimeSpan.FromHours(1));
            Is(_m.Observe(Owned));
            Is(_m.Tick());
        }

        [Fact]
        public void Retrying_from_error_after_the_client_closed_enters_grace()
        {
            StartFailedWithSomethingRunning();
            _m.SetClients(0);
            Is(_m.StartNow(), Effect.Start);
            _m.StartFinished(true, true, true, null);
            Assert.Equal(GroupState.Grace, _m.State);
        }

        [Fact]
        public void Stop_is_retried_once_then_goes_to_error()
        {
            Stopping();
            Is(_m.StopFinished(false, "x"), Effect.Stop);
            Is(_m.StopFinished(false, "y"));
            Assert.Equal(GroupState.Error, _m.State);
            Is(_m.Tick());
        }

        [Fact]
        public void Services_started_by_somebody_else_are_left_alone()
        {
            Is(_m.Observe(Foreign));
            Assert.Equal(GroupState.External, _m.State);
            Is(_m.SetClients(1));
            Is(_m.SetClients(0));
            _clock.Advance(TimeSpan.FromHours(1));
            Is(_m.Tick());
            Is(_m.StopNow());
            Is(_m.SetHold(true));
            Assert.Equal(GroupState.External, _m.State);
        }

        [Fact]
        public void External_becomes_stopped_when_the_services_go_away()
        {
            _m.Observe(Foreign);
            _m.Observe(Down);
            Assert.Equal(GroupState.Stopped, _m.State);
        }

        [Fact]
        public void Start_that_finds_everything_already_running_is_external()
        {
            _m.SetClients(1);
            _m.StartFinished(true, true, ownsAny: false, error: null);
            Assert.Equal(GroupState.External, _m.State);
        }

        [Fact]
        public void Take_over_starts_the_grace_period_when_no_client_is_open()
        {
            _m.Observe(Foreign);
            Is(_m.TakeOver(), Effect.TakeOver);
            Assert.Equal(GroupState.Grace, _m.State);
        }

        [Fact]
        public void Services_stopped_from_outside_are_released()
        {
            Ready();
            Is(_m.Observe(Down), Effect.ReleaseOwnership);
            Assert.Equal(GroupState.Stopped, _m.State);
            // No fight: the client is still open, but we do not start them again.
            Is(_m.SetClients(1));
        }

        [Fact]
        public void Hold_prevents_stopping_until_released()
        {
            Ready();
            _m.SetHold(true);
            _m.SetClients(0);
            _clock.Advance(TimeSpan.FromHours(5));
            Is(_m.Tick());
            Assert.Equal(GroupState.Hold, _m.State);
            _m.SetHold(false);
            Assert.Equal(GroupState.Grace, _m.State);
        }

        [Fact]
        public void Hold_on_a_stopped_group_starts_it()
        {
            Is(_m.SetHold(true), Effect.Start);
            _m.StartFinished(true, true, true, null);
            Assert.Equal(GroupState.Hold, _m.State);
        }

        [Fact]
        public void Hold_during_stop_restarts_even_without_clients()
        {
            Stopping();
            _m.SetHold(true);
            Is(_m.StopFinished(true, null), Effect.Start);
        }

        [Fact]
        public void Manual_start_without_clients_stays_up()
        {
            Is(_m.StartNow(), Effect.Start);
            _m.StartFinished(true, true, true, null);
            Assert.Equal(GroupState.Ready, _m.State);
        }

        [Fact]
        public void Stop_now_during_startup_stops_as_soon_as_the_start_returns()
        {
            _m.SetClients(1);
            Is(_m.StopNow());
            Is(_m.StartFinished(true, true, true, null), Effect.Stop);
        }

        [Fact]
        public void Stop_now_with_a_client_open_does_not_restart()
        {
            Ready();
            Is(_m.StopNow(), Effect.Stop);
            Is(_m.StopFinished(true, null));
            Assert.Equal(GroupState.Stopped, _m.State);
        }

        [Fact]
        public void Paused_group_ignores_clients()
        {
            _m.SetPaused(true);
            Is(_m.SetClients(1));
            Assert.Equal(GroupState.Stopped, _m.State);
            Is(_m.SetPaused(false), Effect.Start);
        }

        [Fact]
        public void Pausing_cancels_a_running_grace_timer()
        {
            Ready();
            _m.SetClients(0);
            _m.SetPaused(true);
            _clock.Advance(TimeSpan.FromHours(1));
            Is(_m.Tick());
            _m.SetPaused(false);
            Assert.Equal(GroupState.Grace, _m.State);
        }

        [Fact]
        public void Fast_startup_owned_services_without_clients_get_a_grace_period()
        {
            Is(_m.Reconcile(0, Owned, hold: false, paused: false));
            Assert.Equal(GroupState.Grace, _m.State);
            _clock.Advance(TimeSpan.FromMinutes(3));
            Is(_m.Tick(), Effect.Stop);
        }

        [Fact]
        public void Resume_gives_a_fresh_grace_period_even_if_the_old_deadline_has_passed()
        {
            Ready();
            _m.SetClients(0);
            _clock.Advance(TimeSpan.FromHours(10));
            _m.Reconcile(0, Owned, false, false);
            Is(_m.Tick());
            Assert.Equal(_clock.UtcNow + TimeSpan.FromMinutes(3), _m.GraceDeadline);
        }

        [Fact]
        public void Reconcile_with_foreign_services_is_external()
        {
            Is(_m.Reconcile(0, Foreign, false, false), Effect.ReleaseOwnership);
            Assert.Equal(GroupState.External, _m.State);
        }

        [Fact]
        public void Reconcile_with_client_open_and_services_down_starts()
        {
            Is(_m.Reconcile(1, Down, false, false), Effect.Start);
        }

        [Fact]
        public void Reconcile_completes_a_half_started_group_when_a_client_is_open()
        {
            Is(_m.Reconcile(1, new Observation { AnyRunning = true, OwnedRunning = true }, false, false), Effect.Start);
        }

        [Fact]
        public void Reconcile_does_not_interrupt_a_running_operation()
        {
            _m.SetClients(1);
            Is(_m.Reconcile(1, Down, false, false));
            Assert.Equal(GroupState.Starting, _m.State);
        }
    }

    public class ClientTrackerTests
    {
        private sealed class Source : IProcessSource
        {
            public List<ProcessInfo> Processes = new List<ProcessInfo>();
            public Dictionary<int, string> Lines = new Dictionary<int, string>();
            public int Reads;
            public IReadOnlyList<ProcessInfo> List() => Processes.ToList();
            public string GetCommandLine(int pid)
            {
                Reads++;
                return Lines.TryGetValue(pid, out var l) ? l : null;
            }
            public void Add(int pid, string name, string line = null)
            {
                Processes.Add(new ProcessInfo { Pid = pid, Name = name });
                if (line != null) Lines[pid] = line;
            }
        }

        private readonly Source _s = new Source();
        private Dictionary<string, int> Count() => new ClientTracker(_s).CountByTarget(ClientDefinition.BuiltIn());

        [Fact]
        public void Matches_process_names_case_insensitively()
        {
            _s.Add(1, "Ssms.exe");
            Assert.Equal(1, Count()["mssql"]);
            Assert.False(Count().ContainsKey("oracle"));
        }

        [Fact]
        public void Java_counts_only_with_a_matching_command_line()
        {
            _s.Add(1, "javaw.exe", @"javaw -jar C:\minecraft.jar");
            Assert.Empty(Count());
            _s.Add(2, "java.exe", @"java -Dide.conf=C:\tools\sqldeveloper\ide\bin\ide.conf");
            Assert.Equal(1, Count()["oracle"]);
        }

        [Fact]
        public void Two_different_clients_count_for_their_own_targets()
        {
            _s.Add(1, "ssms.exe");
            _s.Add(2, "sqldeveloper64W.exe");
            var counts = Count();
            Assert.Equal(1, counts["mssql"]);
            Assert.Equal(1, counts["oracle"]);
        }

        [Fact]
        public void One_client_can_target_several_databases()
        {
            _s.Add(1, "dbeaver.exe");
            var client = new ClientDefinition { Id = "dbeaver", ProcessNames = { "dbeaver" }, Targets = { "mssql", "oracle" } };
            var counts = new ClientTracker(_s).CountByTarget(new[] { client });
            Assert.Equal(1, counts["mssql"]);
            Assert.Equal(1, counts["oracle"]);
        }

        [Fact]
        public void Disabled_clients_are_ignored()
        {
            _s.Add(1, "ssms.exe");
            var clients = ClientDefinition.BuiltIn();
            clients[0].Enabled = false;
            Assert.Empty(new ClientTracker(_s).CountByTarget(clients));
        }

        [Fact]
        public void Command_lines_are_cached_per_pid_and_dropped_when_the_process_exits()
        {
            var tracker = new ClientTracker(_s);
            _s.Add(7, "javaw.exe", "sqldeveloper");
            tracker.CountByTarget(ClientDefinition.BuiltIn());
            tracker.CountByTarget(ClientDefinition.BuiltIn());
            Assert.Equal(1, _s.Reads);
            _s.Processes.Clear();
            tracker.CountByTarget(ClientDefinition.BuiltIn());
            _s.Add(7, "javaw.exe", "something else");
            Assert.Empty(tracker.CountByTarget(ClientDefinition.BuiltIn()));
        }
    }
}
