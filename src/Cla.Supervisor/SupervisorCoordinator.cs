using Cla.Shared;

namespace Cla.Supervisor;

/// <summary>
/// Serializes *state transitions* without forcing emergency STOP to wait for a slow worker startup.
/// Epochs make stale in-flight ARM/start operations unable to re-arm or resurrect a worker after STOP.
/// </summary>
public sealed class SupervisorCoordinator
{
    private readonly ControlStateStore _control;
    private readonly WorkerHost _worker;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _armGate = new(1, 1);
    private long _epoch;
    private bool _desiredArmed;

    public SupervisorCoordinator(ControlStateStore control, WorkerHost worker)
    {
        _control = control;
        _worker = worker;
        _desiredArmed = false;
        _worker.SetStartsAllowed(false);
        _control.SetArmed(false); // fail-safe across supervisor restart
    }

    public bool Armed => _control.Armed;

    public async Task<(bool Armed, bool Worker)> SetArmedAsync(bool armed, CancellationToken ct = default)
    {
        if (!armed)
        {
            await StopAsync();
            return (false, _worker.IsRunning);
        }

        await _armGate.WaitAsync(ct);
        try
        {
            long myEpoch;
            await _stateGate.WaitAsync(ct);
            try
            {
                myEpoch = ++_epoch;
                _desiredArmed = true;
                // Do not expose ARMED until a healthy worker exists.
                _control.SetArmed(false);
                _worker.SetStartsAllowed(true);
            }
            finally { _stateGate.Release(); }

            try
            {
                await _worker.EnsureStartedAsync(ct);
            }
            catch
            {
                var ownsFailure = false;
                await _stateGate.WaitAsync(CancellationToken.None);
                try
                {
                    if (_epoch == myEpoch)
                    {
                        ownsFailure = true;
                        _desiredArmed = false;
                        _worker.SetStartsAllowed(false);
                        _control.SetArmed(false);
                    }
                }
                finally { _stateGate.Release(); }

                if (ownsFailure) await _worker.StopHardAsync(CancellationToken.None);
                throw;
            }

            var shouldStop = false;
            await _stateGate.WaitAsync(CancellationToken.None);
            try
            {
                if (_epoch == myEpoch && _desiredArmed && _worker.StartsAllowed)
                    _control.SetArmed(true);
                else
                    // STOP may have won while startup was in flight.
                    shouldStop = !_desiredArmed || !_worker.StartsAllowed;
            }
            finally { _stateGate.Release(); }

            if (shouldStop) await _worker.StopHardAsync(CancellationToken.None);
            return (_control.Armed, _worker.IsRunning);
        }
        finally { _armGate.Release(); }
    }

    public async Task StopAsync()
    {
        // State becomes safe before any potentially slow process-tree operation.
        await _stateGate.WaitAsync(CancellationToken.None);
        try
        {
            ++_epoch;
            _desiredArmed = false;
            _worker.SetStartsAllowed(false);
            _control.SetArmed(false);
        }
        finally { _stateGate.Release(); }

        await _worker.StopHardAsync(CancellationToken.None);
    }

    public async Task<bool> EnsureWorkerIfArmedAsync(CancellationToken ct = default)
    {
        long observedEpoch;
        await _stateGate.WaitAsync(ct);
        try
        {
            if (!_desiredArmed || !_control.Armed || !_worker.StartsAllowed) return false;
            observedEpoch = _epoch;
        }
        finally { _stateGate.Release(); }

        try
        {
            await _worker.EnsureStartedAsync(ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Emergency STOP/DISARM invalidates an in-flight health barrier. That is a safe state
            // transition, not an HTTP 500-worthy worker fault for the stale caller.
            return false;
        }
        catch (InvalidOperationException) when (!_worker.StartsAllowed)
        {
            return false;
        }

        var stillAllowed = false;
        var shouldStop = false;
        await _stateGate.WaitAsync(CancellationToken.None);
        try
        {
            stillAllowed = _epoch == observedEpoch && _desiredArmed && _control.Armed && _worker.StartsAllowed;
            shouldStop = !stillAllowed && (!_desiredArmed || !_worker.StartsAllowed);
        }
        finally { _stateGate.Release(); }

        if (shouldStop) await _worker.StopHardAsync(CancellationToken.None);
        return stillAllowed;
    }
}
