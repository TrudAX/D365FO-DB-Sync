namespace DBSyncTool.Helpers
{
    /// <summary>
    /// Lets parallel workers pause between two work items so that something can be done while
    /// none of them is busy - used to replace expiring JIT credentials during a run: a new JIT
    /// credential invalidates the previous one, so no table may be in flight while the
    /// connections switch over.
    ///
    /// A worker calls <see cref="EnterAsync"/> before it takes an item and <see cref="Exit"/>
    /// when the item is finished. When the condition is due, the first worker to notice stops
    /// the others at EnterAsync, waits until all items in flight are finished, runs the action,
    /// and then every worker continues. No UI or database dependency, so it can be tested alone.
    /// </summary>
    public sealed class WorkerPauseGate
    {
        private readonly object _sync = new();
        private int _active;
        private bool _pausing;
        private TaskCompletionSource _pauseDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _idle;

        /// <summary>Items currently in flight.</summary>
        public int ActiveCount { get { lock (_sync) return _active; } }

        /// <summary>
        /// Returns when the caller may start an item (counted as active until <see cref="Exit"/>).
        /// <paramref name="isDue"/> is evaluated under a lock and must be cheap. When it is true,
        /// this call waits until no item is active (no time limit), runs
        /// <paramref name="pausedAction"/> and evaluates the condition again; other callers wait
        /// meanwhile. <paramref name="onDraining"/> gets the number of items in flight when the
        /// pause starts (0 = none).
        /// An exception of the action is passed to this caller; the gate opens again.
        /// </summary>
        public async Task EnterAsync(Func<bool> isDue, Func<CancellationToken, Task> pausedAction,
            Action<int>? onDraining, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task wait;
                bool runAction = false;
                int inFlight = 0;
                TaskCompletionSource? done = null;

                lock (_sync)
                {
                    if (_pausing)
                    {
                        wait = _pauseDone.Task;
                    }
                    else if (isDue())
                    {
                        _pausing = true;
                        _pauseDone = done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        runAction = true;
                        inFlight = _active;
                        if (_active == 0)
                        {
                            wait = Task.CompletedTask;
                        }
                        else
                        {
                            _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            wait = _idle.Task;
                        }
                    }
                    else
                    {
                        _active++;
                        return;
                    }
                }

                if (!runAction)
                {
                    await wait.WaitAsync(cancellationToken);
                    continue;
                }

                try
                {
                    onDraining?.Invoke(inFlight);
                    await wait.WaitAsync(cancellationToken);
                    await pausedAction(cancellationToken);
                }
                finally
                {
                    lock (_sync)
                    {
                        _pausing = false;
                        _idle = null;
                    }
                    done!.TrySetResult();
                }
            }
        }

        /// <summary>Marks one item as finished (call exactly once per successful EnterAsync).</summary>
        public void Exit()
        {
            TaskCompletionSource? idle = null;
            lock (_sync)
            {
                if (_active > 0)
                    _active--;
                if (_active == 0)
                    idle = _idle;
            }
            idle?.TrySetResult();
        }
    }
}
