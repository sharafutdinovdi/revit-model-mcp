using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;

namespace RevitModelMcp.Core.Control;

[DataContract]
public sealed class ScriptLoopProfile
{
    [DataMember(Name = "line")] public int Line { get; set; }
    [DataMember(Name = "iterations")] public long Iterations { get; set; }
}

[DataContract]
public sealed class ScriptStageProfile
{
    [DataMember(Name = "name")] public string Name { get; set; } = string.Empty;
    [DataMember(Name = "elapsedMs")] public long ElapsedMs { get; set; }
    [DataMember(Name = "count")] public long Count { get; set; }

    /// <summary>Unrounded total, so many short stages still add up.</summary>
    internal long ElapsedTicks { get; set; }
}

[DataContract]
public sealed class ScriptProfileData
{
    [DataMember(Name = "compileMs")] public long CompileMs { get; set; }
    [DataMember(Name = "executeMs")] public long ExecuteMs { get; set; }
    [DataMember(Name = "finalizeMs")] public long FinalizeMs { get; set; }
    [DataMember(Name = "loops", EmitDefaultValue = false)] public List<ScriptLoopProfile>? Loops { get; set; }
    [DataMember(Name = "stages", EmitDefaultValue = false)] public List<ScriptStageProfile>? Stages { get; set; }
    /// <summary>Stage runs left out because the limit on distinct names was reached.</summary>
    [DataMember(Name = "stagesOmitted", EmitDefaultValue = false)] public long StagesOmitted { get; set; }
}

/// <summary>Cooperative cancellation and profiling hooks injected into script loops at compile time.</summary>
public static class ScriptExecutionGuard
{
    public const int CheckIntervalMs = 50;

    /// <summary>How long loops in cleanup code may still run after a cancellation. Shared by all cleanup of one run.</summary>
    public const int CleanupGraceMs = 5000;
    public const int MaxStageNames = 100;
    public const int MaxStageNameLength = 100;

    /// <summary>Mirrors <see cref="Flow" /> on every thread, so the hot path reads one thread-static field.</summary>
    [ThreadStatic] private static Scope? _current;

    /// <summary>Carries the scope into tasks the script starts. A task that outlives the script keeps its own closed scope.</summary>
    private static readonly AsyncLocal<Scope?> Flow = new(change => _current = change.CurrentValue);

    /// <summary>Nesting depth of cleanup code. It flows into helpers, awaited code and tasks that the cleanup starts.</summary>
    private static readonly AsyncLocal<int> Cleanup = new();

    private static readonly IDisposable NoOp = new NoOpDisposable();

    public static Scope Enter(Action? checkCancellation, bool profileEnabled) => Enter(checkCancellation, profileEnabled, null);

    internal static Scope Enter(Action? checkCancellation, bool profileEnabled, Func<int>? clock)
    {
        var scope = new Scope(checkCancellation, profileEnabled, clock, _current);
        Flow.Value = scope;
        return scope;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Tick(int line)
    {
        var scope = _current;
        if (scope is null) return;
        if (scope.ProfileEnabled) scope.RecordLoop(line);
        scope.CheckIfDue();
    }

    /// <summary>Compiled into the start of every finally block and Dispose method.</summary>
    public static void EnterCleanup() => Cleanup.Value++;

    /// <summary>Compiled into the end of every finally block and Dispose method.</summary>
    public static void LeaveCleanup() => Cleanup.Value--;

    /// <summary>Checks for cancellation outside compiled loops, such as while a lazy result is read.</summary>
    internal static void Check() => _current?.CheckIfDue();

    public static IDisposable Stage(string name)
    {
        var scope = _current;
        if (scope is null || !scope.ProfileEnabled) return NoOp;
        return new StageTimer(scope, name);
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class StageTimer(Scope scope, string name) : IDisposable
    {
        private readonly long _started = Stopwatch.GetTimestamp();

        public void Dispose() => scope.AddStage(name, Stopwatch.GetTimestamp() - _started);
    }

    public sealed class Scope : IDisposable
    {
        private readonly int _ownerThread = Environment.CurrentManagedThreadId;
        private readonly Func<int>? _clock;
        private readonly Scope? _previous;
        private readonly Dictionary<int, long> _loops = [];
        private readonly List<ScriptStageProfile> _stages = [];
        private long _stagesOmitted;
        // Null once the scope is closed, so a task that outlives the script no longer checks.
        private volatile Action? _check;
        private volatile ExceptionDispatchInfo? _cancellation;
        private int _lastCheck;
        private int _cancelledAt;
        // Set until the first check passes and again after a check throws, so the hot path tests one flag.
        private volatile bool _checkNow = true;

        internal Scope(Action? check, bool profileEnabled, Func<int>? clock, Scope? previous)
        {
            _check = check;
            _clock = clock;
            ProfileEnabled = profileEnabled;
            _previous = previous;
        }

        public bool ProfileEnabled { get; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void CheckIfDue()
        {
            var now = _clock is null ? Environment.TickCount : _clock();
            // Unsigned subtraction stays correct when TickCount wraps.
            if (_checkNow || unchecked((uint)(now - _lastCheck)) >= CheckIntervalMs) CheckCancellation(now);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void CheckCancellation(int now)
        {
            // Throw only where the script or a task can catch it. On a raw thread, in a queued work item, or in a callback that runs
            // on the script thread after the script ended, the exception would end Revit. The compiler refuses async void.
            if (Task.CurrentId is null && (_check is null || Environment.CurrentManagedThreadId != _ownerThread)) return;
            if (_cancellation is { } cancellation)
            {
                if (Cleanup.Value > 0 && unchecked((uint)(now - _cancelledAt)) < CleanupGraceMs) return;
                cancellation.Throw();
            }
            try
            {
                _check?.Invoke();
            }
            catch (Exception exception)
            {
                _cancelledAt = now;
                _cancellation = ExceptionDispatchInfo.Capture(exception);
                _checkNow = true;
                if (Cleanup.Value > 0) return;
                throw;
            }
            _lastCheck = now;
            _checkNow = _cancellation is not null;
        }

        /// <summary>Counts one iteration on the script thread. Iterations on other threads are not counted.</summary>
        public void RecordLoop(int line)
        {
            if (Environment.CurrentManagedThreadId != _ownerThread) return;
            _loops.TryGetValue(line, out var count);
            _loops[line] = count + 1;
        }

        /// <summary>Adds one run to the total of its stage. Names are cut to the length limit before they are compared.</summary>
        internal void AddStage(string? name, long elapsedTicks)
        {
            name ??= string.Empty;
            if (name.Length > MaxStageNameLength)
                name = name.Substring(0, char.IsHighSurrogate(name[MaxStageNameLength - 1]) ? MaxStageNameLength - 1 : MaxStageNameLength);
            lock (_stages)
            {
                var stage = _stages.Find(item => item.Name == name);
                if (stage is null)
                {
                    if (_stages.Count == MaxStageNames)
                    {
                        _stagesOmitted++;
                        return;
                    }
                    _stages.Add(stage = new ScriptStageProfile { Name = name });
                }
                stage.Count++;
                stage.ElapsedTicks += elapsedTicks;
            }
        }

        public ScriptProfileData BuildProfile(long compileMs, long executeMs, long finalizeMs)
        {
            lock (_stages)
                return new()
                {
                    CompileMs = compileMs,
                    ExecuteMs = executeMs,
                    FinalizeMs = finalizeMs,
                    Loops = _loops.Count == 0 ? null
                        : _loops.OrderBy(item => item.Key).Select(item => new ScriptLoopProfile { Line = item.Key, Iterations = item.Value }).ToList(),
                    Stages = _stages.Count == 0 ? null : _stages.Select(item => new ScriptStageProfile
                    {
                        Name = item.Name,
                        Count = item.Count,
                        ElapsedMs = (long)(item.ElapsedTicks * 1000.0 / Stopwatch.Frequency)
                    }).ToList(),
                    StagesOmitted = _stagesOmitted
                };
        }

        public void Dispose()
        {
            _check = null;
            Flow.Value = _previous;
        }
    }
}
