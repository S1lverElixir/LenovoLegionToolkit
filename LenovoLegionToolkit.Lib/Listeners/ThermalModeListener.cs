using System;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Listeners;

public class ThermalModeListener(
    WindowsPowerModeController windowsPowerModeController,
    WindowsPowerPlanController windowsPowerPlanController)
    : AbstractWMIListener<ThermalModeListener.ChangedEventArgs, ThermalModeState, int>(WMI.LenovoGameZoneThermalModeEvent.Listen)
{
    public class ChangedEventArgs(ThermalModeState state) : EventArgs
    {
        public ThermalModeState State { get; } = state;
    }

    private readonly ThreadSafeCounter _suppressCounter = new();
    private readonly SemaphoreSlim _changeLock = new(1, 1);
    private int _lastPowerModeState = -1;

    protected override ThermalModeState GetValue(int value)
    {
        var state = (ThermalModeState)value;

        if (!Enum.IsDefined(state))
        {
            Log.Instance.Trace($"Unknown value received: {value}");

            state = ThermalModeState.Unknown;
        }

        return state;
    }

    protected override ChangedEventArgs GetEventArgs(ThermalModeState value) => new(value);

    protected override async Task OnChangedAsync(ThermalModeState state)
    {
        // The WMI handler is async void, so overlapping events must not
        // interleave: the de-duplication below depends on arrival order.
        await _changeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await ProcessChangedAsync(state).ConfigureAwait(false);
        }
        finally
        {
            _changeLock.Release();
        }
    }

    private async Task ProcessChangedAsync(ThermalModeState state)
    {
        Log.Instance.Trace($"ThermalModeListener.OnChangedAsync: state={state}");

        if (state == ThermalModeState.Unknown)
        {
            _suppressCounter.Decrement();
            return;
        }

        var powerModeState = state switch
        {
            ThermalModeState.Quiet => PowerModeState.Quiet,
            ThermalModeState.Balance => PowerModeState.Balance,
            ThermalModeState.Performance => PowerModeState.Performance,
            ThermalModeState.Extreme => PowerModeState.Extreme,
            ThermalModeState.GodMode => PowerModeState.GodMode,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
        };

        Log.Instance.Trace($"ThermalModeListener mapping: ThermalMode={state} -> PowerMode={powerModeState}");

        if (!_suppressCounter.Decrement())
        {
            Log.Instance.Trace($"Suppressed.");
            // Remember what the EC switched to anyway: otherwise the next real
            // event that lands on the previously announced mode is dropped.
            Interlocked.Exchange(ref _lastPowerModeState, (int)powerModeState);
            return;
        }

        await windowsPowerModeController.SetPowerModeAsync(powerModeState, skipThrottle: true).ConfigureAwait(false);
        await windowsPowerPlanController.SetPowerPlanAsync(powerModeState, skipThrottle: true).ConfigureAwait(false);

        // Publish only after the mode was applied, only where
        // PowerModeListener does not run (it publishes on its own), and only
        // when the mode actually changed: the EC can re-emit the current mode.
        var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
        if (!Compatibility.IsLegion(mi.LegionSeries)
            && Interlocked.Exchange(ref _lastPowerModeState, (int)powerModeState) != (int)powerModeState)
            PowerModeNotificationPublisher.Publish(powerModeState);
    }

    public void SuppressNext()
    {
        Log.Instance.Trace($"Suppressing next...");

        _suppressCounter.Increment();
    }
}
