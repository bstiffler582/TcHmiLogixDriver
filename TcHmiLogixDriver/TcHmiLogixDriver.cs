using Logix.Driver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TcHmiLogixDriver.Logix;
using TcHmiLogixDriver.Logix.Symbols;
using TcHmiSrv.Core;
using TcHmiSrv.Core.General;
using TcHmiSrv.Core.Listeners;
using TcHmiSrv.Core.Tools.DynamicSymbols;
using TcHmiSrv.Core.Tools.Json.Extensions;
using TcHmiSrv.Core.Tools.Json.Newtonsoft;
using TcHmiSrv.Core.Tools.Management;

namespace TcHmiLogixDriver
{
    // Represents the default type of the TwinCAT HMI server extension.
    public class TcHmiLogixDriver : IServerExtension
    {
        private readonly RequestListener requestListener = new();
        private readonly ConfigListener configListener = new();
        private readonly ShutdownListener shutdownListener = new();

        // written under initialize; read from symbol loads on driver threads
        private volatile LogixDriverConfig configuration = new();

        // Shared between request handling and driver connection events (raised on driver monitor
        // threads). Published by reference swap; drivers and symbolProvider are never mutated after
        // publishing (symbolProvider is copy-on-write), diagnostics entries are concurrent.
        private volatile IReadOnlyDictionary<string, IDriver> drivers = new Dictionary<string, IDriver>();
        private volatile DynamicSymbolsProvider symbolProvider = new();
        private volatile LogixDriverDiagnostics diagnostics = new();

        private readonly SemaphoreSlim initialize = new(1, 1);
        // Serializes symbol loads and every publish of symbolProvider/drivers.
        private readonly SemaphoreSlim symbolsGate = new(1, 1);
        // 1 while a ListSymbols-triggered mapping refresh is running
        private int refreshingMappings;

        // Cancelled first thing on shutdown: aborts connect attempts and waits on the gates, and
        // stops new work, so the container process can exit (and release the native DLL) quickly.
        private readonly CancellationTokenSource shutdown = new();
        // How long shutdown waits on each of: an in-progress create, and driver disposal.
        private static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(2);

        // Disposal of replaced drivers, which runs in the background (see RetireDrivers).
        private readonly object retiringLock = new();
        private Task retiring = Task.CompletedTask;

        private static bool IsEngineering => TcHmiApplication.Path.Contains(".engineering_servers");

        // Called after the TwinCAT HMI server loaded the server extension.
        public ErrorValue Init()
        {
            //TcHmiApplication.AsyncDebugHost.WaitForDebugger(true);

            // server event handling
            requestListener.OnRequestAsync += OnRequestAsync;
            configListener.OnChangeAsync += OnConfigChangeAsync;
            shutdownListener.OnShutdownAsync += OnShutdownAsync;

            return ErrorValue.HMI_SUCCESS;
        }

        // Raised on the driver's connection monitor thread: keep it quick and non-blocking.
        // Reconnection is handled by the driver itself; only diagnostics and the tag tree need updating.
        private void DriverConnectionStateChanged(object? sender, ConnectionStateChangedEventArgs e)
        {
            // ignore events from drivers being torn down by a config change
            if (sender is not IDriver driver || !IsCurrent(driver))
                return;

            diagnostics.Targets[driver.Target.Name] = new TargetDiagnostics(e.IsConnected, driver.ControllerInfo);

            if (e.IsConnected)
                _ = LoadDriverSymbolsAsync(driver);
        }

        private bool IsCurrent(IDriver driver) =>
            drivers.TryGetValue(driver.Target.Name, out var current) && ReferenceEquals(current, driver);

        // configuration updated
        private async Task OnConfigChangeAsync(object sender, TcHmiSrv.Core.Listeners.ConfigListenerEventArgs.OnChangeEventArgs e)
        {
            if (e.Path != "Targets")
                return;

            // Wait rather than skip: a config change arriving mid-create must still be applied.
            // The config is read under the lock so the last pass to run applies the latest one,
            // and an unchanged config doesn't tear down connected drivers.
            try
            {
                await initialize.WaitAsync(shutdown.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                var config = await TcHmiApplication.AsyncHost.GetConfigValueAsync(TcHmiApplication.Context, "Targets");

                var targets = new Dictionary<string, TargetConfig>();
                foreach (var target in config.Keys)
                {
                    var targetConfig = TcHmiJsonSerializer.Deserialize<TargetConfig>(config[target].ToJson(), false);
                    targets.Add(target, targetConfig);
                }

                var newConfig = new LogixDriverConfig(targets);
                if (newConfig.Equals(configuration))
                    return;

                configuration = newConfig;
                await CreateDriversAsync(shutdown.Token);
            }
            finally
            {
                initialize.Release();
            }
        }

        // Caller must hold initialize.
        private async Task CreateDriversAsync(CancellationToken token)
        {
            try
            {
                var newDrivers = new Dictionary<string, IDriver>();
                var newDiagnostics = new LogixDriverDiagnostics();

                foreach (var (targetName, config) in configuration.Targets)
                {
                    var target = new Target(
                            name: targetName,
                            gateway: config.targetAddress,
                            path: config.targetSlot,
                            timeoutMs: config.timeout,
                            heartbeatInterval: TimeSpan.FromSeconds(5));

                    target.MaxConcurrentOperations = config.maxConcurrentOperations;

                    var driver = Driver.Create(
                        target,
                        new LogixSymbolValueResolver());

                    newDrivers.Add(targetName, driver);
                    newDiagnostics.Targets[targetName] = new TargetDiagnostics();
                }

                IEnumerable<IDriver> oldDrivers;
                DynamicSymbolsProvider oldSymbols;
                // A symbol load holds symbolsGate for a whole tag read, which can't be cancelled;
                // waiting for it can. The new drivers haven't connected yet, so disposing them is instant.
                try
                {
                    await symbolsGate.WaitAsync(token);
                }
                catch (OperationCanceledException)
                {
                    foreach (var driver in newDrivers.Values)
                        driver.Dispose();
                    throw;
                }
                try
                {
                    // Publish before connecting so the connection events below are recognised as current.
                    // Under symbolsGate so an in-progress symbol load for an old driver can't publish afterwards.
                    oldDrivers = drivers.Values;
                    oldSymbols = symbolProvider;
                    diagnostics = newDiagnostics;
                    symbolProvider = new DynamicSymbolsProvider();
                    drivers = newDrivers;
                }
                finally
                {
                    symbolsGate.Release();
                }

                RetireDrivers(oldDrivers, oldSymbols);

                foreach (var driver in newDrivers.Values)
                    driver.ConnectionStateChanged += DriverConnectionStateChanged;

                // Symbols load from the Connected event (subscribed above, before any transition can happen),
                // and a failed first attempt is retried by the driver's reconnect loop. Cancelled by shutdown,
                // which would otherwise wait for an unreachable controller's probe to time out.
                await Task.WhenAll(newDrivers.Values.Select(d => d.TryConnectAsync(token)));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // shutting down
            }
            catch (Exception ex)
            {
                await TcHmiAsyncLogger.SendAsync(Severity.Error, $"{ex.Message}\n{ex.StackTrace}", []);
            }
        }

        // Loads the driver's tag tree and (re)creates its symbol. Fire-and-forget from connection
        // events, so it logs rather than throws.
        private async Task LoadDriverSymbolsAsync(IDriver driver)
        {
            var targetName = driver.Target.Name;

            try
            {
                await symbolsGate.WaitAsync(shutdown.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                // Outside engineering the tag tree is loaded once; in engineering it's reloaded on every
                // connect, since the PLC program may have been changed.
                if (!IsCurrent(driver) || !driver.IsConnected)
                    return;
                if (symbolProvider.ContainsKey(targetName) && !IsEngineering)
                    return;
                if (!configuration.Targets.TryGetValue(targetName, out var config))
                    return;

                // reloading (engineering only): forget what was read before, the program may have changed
                if (symbolProvider.ContainsKey(targetName))
                    driver.Tags.Refresh();

                await driver.LoadTagsAsync(config.tagSelector);

                // copy-on-write: requests may be enumerating the current provider
                var current = symbolProvider;
                var next = new DynamicSymbolsProvider();
                foreach (var entry in current)
                {
                    if (entry.Key != targetName)
                        next.Add(entry.Key, entry.Value);
                }
                // built (mapping tree included) before it's published, so requests never see an empty tree
                next.Add(targetName, await LogixSymbol.CreateAsync(driver, config.tagSelector));

                symbolProvider = next;

                if (current.TryGetValue(targetName, out var oldSymbol))
                    (oldSymbol as LogixSymbol)?.Dispose();
            }
            // the driver was disposed underneath the tag read by shutdown or a config change
            catch (Exception) when (shutdown.IsCancellationRequested || !IsCurrent(driver))
            {
            }
            catch (Exception ex)
            {
                await TcHmiAsyncLogger.SendAsync(Severity.Error, $"Loading symbols for target {targetName} failed: {ex.Message}", []);
            }
            finally
            {
                symbolsGate.Release();
            }
        }

        // Called when a client requests a symbol from the domain of the TwinCAT HMI server extension.
        private async Task OnRequestAsync(object sender, TcHmiSrv.Core.Listeners.RequestListenerEventArgs.OnRequestEventArgs e)
        {
            var ret = ErrorValue.HMI_SUCCESS;
            var context = e.Context;
            var commands = e.Commands;

            // one snapshot for the whole request; a concurrent symbol load publishes a new provider
            var provider = symbolProvider;

            try
            {
                // Mappings only change without a symbol reload in engineering. Not awaited, so the
                // server's ListSymbols isn't held up; later reads use the refreshed tree.
                if (IsEngineering && commands.Count == 1 && commands.First().Mapping == "ListSymbols")
                    _ = RefreshMappingsAsync(provider.Values.OfType<LogixSymbol>().ToList());

                foreach (var command in await provider.HandleCommandsAsync(commands, context))
                {
                    var mapping = command.Mapping;

                    try
                    {
                        switch (command.Mapping)
                        {
                            case "Diagnostics":
                                command.ExtensionResult = TcHmiLogixDriverErrorValue.TcHmiLogixDriverSuccess;
                                command.ReadValue = diagnostics.ToValue();
                                break;

                            default:
                                command.ExtensionResult = TcHmiLogixDriverErrorValue.TcHmiLogixDriverFail;
                                command.ResultString = "Unknown command '" + command.Mapping + "' not handled.";
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        command.ExtensionResult = Convert.ToUInt32(TcHmiLogixDriverErrorValue.TcHmiLogixDriverFail);
                        command.ResultString =
                            await TcHmiAsyncLogger.LocalizeAsync(context, "ERROR_CALL_COMMAND", mapping, ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                throw new TcHmiException(ex.Message, ret == ErrorValue.HMI_SUCCESS ? ErrorValue.HMI_E_EXTENSION : ret);
            }
        }

        // Refreshes each symbol's mapping tree. Fire-and-forget from ListSymbols requests, so it
        // logs rather than throws. Skipped while a previous pass is still running.
        private async Task RefreshMappingsAsync(IReadOnlyList<LogixSymbol> symbols)
        {
            if (Interlocked.Exchange(ref refreshingMappings, 1) == 1)
                return;

            try
            {
                foreach (var symbol in symbols)
                {
                    if (shutdown.IsCancellationRequested)
                        return;
                    await symbol.UpdateMappedSymbolsAsync();
                }
            }
            catch (Exception) when (shutdown.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                await TcHmiAsyncLogger.SendAsync(Severity.Error, $"Refreshing symbol mappings failed: {ex.Message}", []);
            }
            finally
            {
                Volatile.Write(ref refreshingMappings, 0);
            }
        }

        // Disposes replaced drivers (and the symbols that used them) in the background, all at once.
        // Driver.Dispose blocks until in-flight PLC operations finish, for up to 5 s each: against an
        // unreachable controller a reconnect probe is usually in flight. It must not hold the locks.
        private void RetireDrivers(IEnumerable<IDriver> toRetire, IEnumerable<KeyValuePair<string, Symbol>> symbols)
        {
            foreach (var symbol in symbols)
                (symbol.Value as LogixSymbol)?.Dispose();

            var disposals = toRetire.Select(driver =>
            {
                driver.ConnectionStateChanged -= DriverConnectionStateChanged;
                return Task.Run(() =>
                {
                    try
                    {
                        driver.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _ = TcHmiAsyncLogger.SendAsync(Severity.Warning, $"Disposing driver {driver.Target.Name} failed: {ex.Message}", []);
                    }
                });
            }).ToList();

            lock (retiringLock)
                retiring = Task.WhenAll(disposals.Append(retiring));
        }

        // cleanup
        private async Task OnShutdownAsync(object? sender, TcHmiSrv.Core.Listeners.ShutdownListenerEventArgs.OnShutdownEventArgs e)
        {
            requestListener.OnRequestAsync -= OnRequestAsync;
            configListener.OnChangeAsync -= OnConfigChangeAsync;
            shutdownListener.OnShutdownAsync -= OnShutdownAsync;

            await shutdown.CancelAsync();

            // Once cancelled, an in-progress create finishes almost at once; bounded anyway so it can't
            // hold up the exit. If it's still running, a create that publishes after this point only
            // leaves drivers that never connect (their connect is cancelled), and the process is exiting.
            var locked = await initialize.WaitAsync(ShutdownWait);
            try
            {
                // symbolsGate isn't taken: a symbol load can hold it for a whole tag read. Loads check
                // IsCurrent under it, and nothing is current after this.
                var toClean = drivers.Values;
                var oldSymbols = symbolProvider;
                drivers = new Dictionary<string, IDriver>();
                symbolProvider = new DynamicSymbolsProvider();
                RetireDrivers(toClean, oldSymbols);
            }
            finally
            {
                if (locked)
                    initialize.Release();
            }

            // Give drivers a moment to close their PLC connections cleanly, but don't wait out a
            // stuck native operation: the process exiting releases everything anyway.
            Task pending;
            lock (retiringLock)
                pending = retiring;

            if (await Task.WhenAny(pending, Task.Delay(ShutdownWait)) != pending)
                await TcHmiAsyncLogger.SendAsync(Severity.Warning, $"Drivers still disposing after {ShutdownWait.TotalSeconds} s; shutting down anyway.", []);

            // The semaphores and the token source aren't disposed: a late config change or symbol
            // load may still touch them, and they hold no unmanaged resources in this usage.
        }
    }
}
