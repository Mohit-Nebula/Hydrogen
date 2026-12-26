namespace Hydrogen.Core.Services;

public enum StudyTimerMode
{
    Pomodoro,
    MockTest
}

public enum StudyTimerPhase
{
    Focus,
    Break,
    Exam
}

public enum TimerUrgencyLevel
{
    Normal,
    Warning,
    Critical
}

public sealed record MockTestReport(
    int AttemptedQuestions,
    int TotalQuestions,
    double CompletionPercent,
    int TimeUsedSeconds,
    double? AverageSecondsPerQuestion,
    IReadOnlyList<int> FlaggedQuestions);

/// <summary>
/// Manages Pomodoro study intervals and Mock Test / KPP countdowns with question pace metrics.
/// Thread-safe state with 1-second tick updates.
/// </summary>
public sealed class StudyTimerService : IDisposable
{
    private readonly Timer _timer;
    private readonly object _lock = new();
    private readonly List<int> _flaggedQuestions = new();

    private StudyTimerMode _mode = StudyTimerMode.Pomodoro;
    private StudyTimerPhase _phase = StudyTimerPhase.Focus;
    private int _focusMinutes = 25;
    private int _breakMinutes = 5;
    private int _testMinutes = 30;
    private int _totalQuestions = 30;
    private int _solvedQuestions;
    private int _completedPomodoros;
    private int _totalSeconds = 25 * 60;
    private int _remainingSeconds = 25 * 60;
    private bool _isRunning;
    private bool _disposed;

    public StudyTimerService()
    {
        _timer = new Timer(OnTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public event EventHandler? Tick;
    public event EventHandler<StudyTimerPhase>? PhaseCompleted;
    public event EventHandler? StateChanged;

    public StudyTimerMode Mode { get { lock (_lock) return _mode; } }
    public StudyTimerPhase Phase { get { lock (_lock) return _phase; } }
    public int FocusMinutes { get { lock (_lock) return _focusMinutes; } }
    public int BreakMinutes { get { lock (_lock) return _breakMinutes; } }
    public int TestMinutes { get { lock (_lock) return _testMinutes; } }
    public int TotalQuestions { get { lock (_lock) return _totalQuestions; } }
    public int SolvedQuestions { get { lock (_lock) return _solvedQuestions; } }
    public int CompletedPomodoros { get { lock (_lock) return _completedPomodoros; } }
    public int TotalSeconds { get { lock (_lock) return _totalSeconds; } }
    public int RemainingSeconds { get { lock (_lock) return _remainingSeconds; } }
    public bool IsRunning { get { lock (_lock) return _isRunning; } }

    public IReadOnlyList<int> FlaggedQuestions
    {
        get { lock (_lock) return _flaggedQuestions.ToArray(); }
    }

    public int ElapsedSeconds
    {
        get { lock (_lock) return Math.Max(0, _totalSeconds - _remainingSeconds); }
    }

    public double ProgressFraction
    {
        get
        {
            lock (_lock)
            {
                return _totalSeconds > 0
                    ? Math.Clamp((double)_remainingSeconds / _totalSeconds, 0.0, 1.0)
                    : 0.0;
            }
        }
    }

    public double? AverageSecondsPerQuestion
    {
        get
        {
            lock (_lock)
            {
                if (_solvedQuestions <= 0) return null;
                int elapsed = Math.Max(1, _totalSeconds - _remainingSeconds);
                return Math.Round((double)elapsed / _solvedQuestions, 1);
            }
        }
    }

    public TimerUrgencyLevel Urgency
    {
        get
        {
            lock (_lock)
            {
                if (_remainingSeconds <= 60) return TimerUrgencyLevel.Critical;
                if (_remainingSeconds <= 300) return TimerUrgencyLevel.Warning;
                return TimerUrgencyLevel.Normal;
            }
        }
    }

    public string FormattedClock
    {
        get
        {
            lock (_lock)
            {
                return FormatSeconds(_remainingSeconds);
            }
        }
    }

    public static string FormatSeconds(int totalSec)
    {
        totalSec = Math.Max(0, totalSec);
        int h = totalSec / 3600;
        int m = (totalSec % 3600) / 60;
        int s = totalSec % 60;
        return h > 0 ? $"{h}:{m:D2}:{s:D2}" : $"{m:D2}:{s:D2}";
    }

    public void SetMode(StudyTimerMode mode)
    {
        lock (_lock)
        {
            _mode = mode;
            _phase = mode == StudyTimerMode.Pomodoro ? StudyTimerPhase.Focus : StudyTimerPhase.Exam;
            ResetInternal();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetPomodoroPreset(int focusMinutes, int breakMinutes)
    {
        lock (_lock)
        {
            _mode = StudyTimerMode.Pomodoro;
            _focusMinutes = Math.Clamp(focusMinutes, 1, 240);
            _breakMinutes = Math.Clamp(breakMinutes, 1, 60);
            _phase = StudyTimerPhase.Focus;
            ResetInternal();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SwitchPomodoroPhase()
    {
        lock (_lock)
        {
            _mode = StudyTimerMode.Pomodoro;
            _phase = _phase == StudyTimerPhase.Focus ? StudyTimerPhase.Break : StudyTimerPhase.Focus;
            ResetInternal();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ConfigureMockTest(int minutes, int totalQuestions)
    {
        lock (_lock)
        {
            _mode = StudyTimerMode.MockTest;
            _phase = StudyTimerPhase.Exam;
            _testMinutes = Math.Clamp(minutes, 1, 360);
            _totalQuestions = Math.Clamp(totalQuestions, 1, 500);
            ResetInternal();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleRunning()
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (_isRunning)
            {
                _isRunning = false;
                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            else
            {
                if (_remainingSeconds <= 0)
                {
                    ResetInternal();
                }
                _isRunning = true;
                _timer.Change(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            }
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (!_isRunning) return;
            _isRunning = false;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Reset()
    {
        lock (_lock)
        {
            ResetInternal();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void MarkQuestionSolved()
    {
        lock (_lock)
        {
            if (_solvedQuestions < _totalQuestions)
            {
                _solvedQuestions++;
            }
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool FlagCurrentQuestion()
    {
        bool added = false;
        lock (_lock)
        {
            int nextQ = Math.Min(_totalQuestions, _solvedQuestions + 1);
            if (!_flaggedQuestions.Contains(nextQ))
            {
                _flaggedQuestions.Add(nextQ);
                _flaggedQuestions.Sort();
                added = true;
            }
        }
        if (added)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        return added;
    }

    public MockTestReport GetTestReport()
    {
        lock (_lock)
        {
            int used = Math.Max(0, _totalSeconds - _remainingSeconds);
            double pct = _totalQuestions > 0
                ? Math.Round((_solvedQuestions * 100.0) / _totalQuestions, 1)
                : 0;
            double? pace = _solvedQuestions > 0
                ? Math.Round((double)Math.Max(1, used) / _solvedQuestions, 1)
                : null;
            return new MockTestReport(
                _solvedQuestions,
                _totalQuestions,
                pct,
                used,
                pace,
                _flaggedQuestions.ToArray());
        }
    }

    private void ResetInternal()
    {
        _isRunning = false;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        int mins = _mode == StudyTimerMode.Pomodoro
            ? (_phase == StudyTimerPhase.Focus ? _focusMinutes : _breakMinutes)
            : _testMinutes;

        _totalSeconds = Math.Max(60, mins * 60);
        _remainingSeconds = _totalSeconds;
        _solvedQuestions = 0;
        _flaggedQuestions.Clear();
    }

    private void OnTick(object? state)
    {
        StudyTimerPhase? completed = null;
        lock (_lock)
        {
            if (_disposed || !_isRunning) return;

            if (_remainingSeconds > 0)
            {
                _remainingSeconds--;
            }

            if (_remainingSeconds <= 0)
            {
                _isRunning = false;
                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                completed = _phase;

                if (_mode == StudyTimerMode.Pomodoro)
                {
                    if (_phase == StudyTimerPhase.Focus)
                    {
                        _completedPomodoros++;
                        _phase = StudyTimerPhase.Break;
                    }
                    else
                    {
                        _phase = StudyTimerPhase.Focus;
                    }
                    int nextMins = _phase == StudyTimerPhase.Focus ? _focusMinutes : _breakMinutes;
                    _totalSeconds = Math.Max(60, nextMins * 60);
                    _remainingSeconds = _totalSeconds;
                }
            }
        }

        Tick?.Invoke(this, EventArgs.Empty);
        if (completed.HasValue)
        {
            PhaseCompleted?.Invoke(this, completed.Value);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _isRunning = false;
            _timer.Dispose();
        }
    }
}
