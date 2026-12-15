using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DbRamSaver.Core
{
    /// <summary>Implements the privileged `apply` and `restore` operations.</summary>
    public sealed class Applier
    {
        private readonly IServiceManager _services;
        private readonly IStateStore _state;
        private readonly IReadOnlyList<IDatabaseProvider> _providers;
        private readonly ILog _log;
        private readonly IRegistry _registry;
        private readonly IRegistryEditor _registryEditor;

        public Applier(IServiceManager services, IStateStore state, IReadOnlyList<IDatabaseProvider> providers, ILog log,
                       IRegistry registry = null, IRegistryEditor registryEditor = null)
        {
            _registry = registry;
            _registryEditor = registryEditor;
            _services = services;
            _state = state;
            _providers = providers;
            _log = log;
        }

        /// <summary>
        /// Builds a config from the databases ticked in the installer, keeping everything else
        /// (clients, wait time, extra services, language) from the existing config.
        /// </summary>
        public Config FromSelection(Config existing, IEnumerable<string> instanceKeys)
        {
            var keys = new HashSet<string>(instanceKeys, StringComparer.OrdinalIgnoreCase);
            var config = Json.Deserialize<Config>(Json.Serialize(existing));
            config.Instances = new List<ManagedInstance>();

            foreach (var provider in _providers)
                foreach (var detected in provider.Detect().Where(i => keys.Contains(i.Key)))
                {
                    var old = existing.Instances.FirstOrDefault(m => m.Provider == provider.Id &&
                              string.Equals(m.Name, detected.Name, StringComparison.OrdinalIgnoreCase));
                    var extras = old?.ExtraServices.Where(x => detected.OptionalServices.Contains(x, StringComparer.OrdinalIgnoreCase)).ToList()
                                 ?? new List<string>();
                    config.Instances.Add(ToManaged(detected, extras));
                }
            return config;
        }

        public static ManagedInstance ToManaged(DbInstance detected, IEnumerable<string> extras)
        {
            var chosen = extras.ToList();
            return new ManagedInstance
            {
                Provider = detected.ProviderId,
                Name = detected.Name,
                Services = detected.Services.ToList(),
                ExtraServices = chosen,
                // SQL Server's side services would come up at boot (some of them pulling the engine
                // with them), so they are kept on Manual. Oracle's optional services are not touched.
                Companions = detected.ProviderId == ServiceNameRules.Mssql
                    ? detected.OptionalServices.Except(chosen, StringComparer.OrdinalIgnoreCase).ToList()
                    : new List<string>()
            };
        }

        public IReadOnlyList<string> Verify(Config config)
        {
            var errors = config.Validate();
            var existing = new HashSet<string>(_services.GetServiceNames(), StringComparer.OrdinalIgnoreCase);
            foreach (var service in config.Instances.SelectMany(i => i.AllServices))
                if (!existing.Contains(service)) errors.Add($"Service '{service}' does not exist on this computer.");
            return errors;
        }

        public void Apply(Config config, string configPath, bool stopNow)
        {
            var errors = Verify(config);
            if (errors.Count > 0) throw new InvalidDataException(string.Join(" ", errors));

            var managed = new HashSet<string>(config.Instances.SelectMany(i => i.AllServices), StringComparer.OrdinalIgnoreCase);

            _state.Update(state =>
            {
                // Services that are no longer managed get their original start type back.
                foreach (var original in state.Originals.Where(o => !managed.Contains(o.Service)).ToList())
                {
                    RestoreOne(original);
                    state.Originals.Remove(original);
                }
                // Originals are recorded once; a later apply must not record our own "Manual".
                foreach (var service in managed)
                {
                    if (state.Originals.Any(o => string.Equals(o.Service, service, StringComparison.OrdinalIgnoreCase))) continue;
                    var current = _services.GetStartType(service);
                    if (current == ServiceStartType.Unknown) continue;
                    state.Originals.Add(new OriginalStartType { Service = service, StartType = current.ToString() });
                }
            });

            // The originals are on disk before the first start type changes.
            var required = new HashSet<string>(config.Instances.SelectMany(i => i.Services.Concat(i.ExtraServices)), StringComparer.OrdinalIgnoreCase);
            foreach (var service in managed)
            {
                var current = _services.GetStartType(service);
                var automatic = current == ServiceStartType.Automatic || current == ServiceStartType.AutomaticDelayed;
                if (automatic || (current == ServiceStartType.Disabled && required.Contains(service)))
                {
                    _log.Info($"{service}: {current} -> Manual");
                    _services.SetStartType(service, ServiceStartType.Manual);
                }
            }

            EnableOracleAutostart(config);

            if (stopNow)
            {
                _state.Update(state =>
                {
                    foreach (var instance in config.Instances)
                    {
                        var group = state.Group(instance.Provider);
                        foreach (var service in instance.Services.Concat(instance.ExtraServices))
                        {
                            var run = _services.GetState(service);
                            if (run == ServiceRunState.Stopped || run == ServiceRunState.NotFound) continue;
                            if (!group.OwnedServices.Contains(service, StringComparer.OrdinalIgnoreCase)) group.OwnedServices.Add(service);
                            group.StopRequested = true;
                        }
                    }
                });
            }

            Json.WriteFileAtomic(configPath, config);
        }

        // Without ORA_<SID>_AUTOSTART = TRUE the Windows service starts but the database stays closed.
        private void EnableOracleAutostart(Config config)
        {
            if (_registryEditor == null) return;
            var oracle = _providers.OfType<OracleProvider>().FirstOrDefault();
            if (oracle == null) return;
            var sids = new HashSet<string>(config.Instances.Where(i => i.Provider == oracle.Id).Select(i => i.Name), StringComparer.OrdinalIgnoreCase);

            _state.Update(state =>
            {
                foreach (var original in state.RegistryOriginals.Where(o => !sids.Contains(o.Instance)).ToList())
                    if (RestoreOne(original)) state.RegistryOriginals.Remove(original);
            });

            foreach (var sid in sids)
            {
                var current = oracle.FindAutostart(sid);
                if (current == null)
                {
                    _log.Warn($"The Oracle home of {sid} was not found; ORA_{sid}_AUTOSTART was not checked.");
                    continue;
                }
                if (IsTrue(current.Value)) continue;
                // As with start types, the original is on disk before the value changes.
                _state.Update(state =>
                {
                    state.RegistryOriginals.RemoveAll(o => string.Equals(o.Instance, sid, StringComparison.OrdinalIgnoreCase));
                    state.RegistryOriginals.Add(current);
                });
                _log.Info($"{current.Name}: {current.Value ?? "(not set)"} -> TRUE");
                _registryEditor.SetValue(current.Key, current.Wow32, current.Name, "TRUE");
            }
        }

        private static bool IsTrue(string value) => string.Equals(value, "TRUE", StringComparison.OrdinalIgnoreCase);

        private bool RestoreOne(OriginalRegistryValue original)
        {
            try
            {
                if (_registry == null || _registryEditor == null) return false;
                // Only our own kind of value, in our own kind of place, is ever written back.
                if (original.Key == null || !original.Key.StartsWith(@"SOFTWARE\ORACLE\KEY_", StringComparison.OrdinalIgnoreCase)) return true;
                if (original.Name != "ORA_" + original.Instance + "_AUTOSTART") return true;
                _registry.GetValues(original.Key, original.Wow32).TryGetValue(original.Name, out var current);
                if (!IsTrue(current))
                {
                    _log.Info($"{original.Name}: changed by someone else, leaving it alone.");
                    return true;
                }
                _log.Info($"{original.Name}: TRUE -> {original.Value ?? "(not set)"}");
                if (original.Value == null) _registryEditor.DeleteValue(original.Key, original.Wow32, original.Name);
                else _registryEditor.SetValue(original.Key, original.Wow32, original.Name, original.Value);
                return true;
            }
            catch (Exception ex)
            {
                _log.Error($"Could not restore {original.Name}", ex);
                return false;
            }
        }

        /// <summary>Puts every recorded start type and registry value back. Returns the number that could not be restored.</summary>
        public int RestoreAll()
        {
            var failures = 0;
            _state.Update(state =>
            {
                foreach (var original in state.RegistryOriginals.ToList())
                {
                    if (RestoreOne(original)) state.RegistryOriginals.Remove(original);
                    else failures++;
                }
                foreach (var original in state.Originals.ToList())
                {
                    if (RestoreOne(original)) state.Originals.Remove(original);
                    else failures++;
                }
            });
            return failures;
        }

        private bool RestoreOne(OriginalStartType original)
        {
            try
            {
                if (!Config.IsManageableByAnyProvider(original.Service)) return true;
                var current = _services.GetStartType(original.Service);
                if (current != ServiceStartType.Manual)
                {
                    _log.Info($"{original.Service}: start type is {current} (changed by someone else or service removed), leaving it alone.");
                    return true;
                }
                if (!Enum.TryParse(original.StartType, out ServiceStartType type) || type == ServiceStartType.Unknown || type == ServiceStartType.Manual)
                    return true;
                _log.Info($"{original.Service}: Manual -> {type}");
                _services.SetStartType(original.Service, type);
                return true;
            }
            catch (Exception ex)
            {
                _log.Error($"Could not restore {original.Service}", ex);
                return false;
            }
        }
    }
}
