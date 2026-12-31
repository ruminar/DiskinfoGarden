using System.Windows;
using System.Windows.Threading;
using DiskinfoGarden.Core.Models;

namespace DiskinfoGarden.App.ViewModels;

public sealed class ScanProgressThrottle : IProgress<ScanProgress>
{
    private readonly Dispatcher _dispatcher;
    private readonly Action<ScanProgress> _onProgress;
    private readonly long _minIntervalTicks;
    private long _lastDispatchTicks;
    private int _pendingDispatch;
    private ScanProgress? _latest;

    public ScanProgressThrottle(Action<ScanProgress> onProgress, int intervalMs = 150)
    {
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _onProgress = onProgress;
        _minIntervalTicks = TimeSpan.FromMilliseconds(intervalMs).Ticks;
    }

    public void Report(ScanProgress value)
    {
        Volatile.Write(ref _latest, value);
        long now = DateTime.UtcNow.Ticks;
        bool isTerminal = value.Phase is "完了" or "中断済" || value.Phase.Contains("中断");

        if (!isTerminal && now - Volatile.Read(ref _lastDispatchTicks) < _minIntervalTicks)
        {
            return;
        }

        if (Interlocked.Exchange(ref _pendingDispatch, 1) == 1 && !isTerminal)
        {
            return;
        }

        Volatile.Write(ref _lastDispatchTicks, now);
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _pendingDispatch, 0);
            var snapshot = Volatile.Read(ref _latest);
            if (snapshot is not null)
            {
                _onProgress(snapshot);
            }
        });
    }
}
