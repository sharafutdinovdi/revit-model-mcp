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
}

[DataContract]
public sealed class ScriptProfileData
{
    [DataMember(Name = "compileMs")] public long CompileMs { get; set; }
    [DataMember(Name = "executeMs")] public long ExecuteMs { get; set; }
    [DataMember(Name = "finalizeMs")] public long FinalizeMs { get; set; }
    [DataMember(Name = "loops", EmitDefaultValue = false)] public List<ScriptLoopProfile>? Loops { get; set; }
    [DataMember(Name = "stages", EmitDefaultValue = false)] public List<ScriptStageProfile>? Stages { get; set; }
}

/// <summary>Cooperative cancellation and profiling hooks injected into script loops at compile time.</summary>
public static class ScriptExecutionGuard
{
    public const int CheckIntervalMs = 50;

    [ThreadStatic] private static Scope? _current;

    private static readonly IDisposable NoOp = new NoOpDisposable();

    public static Scope Enter(Action? checkCancellation, bool profileEnabled) => Enter(checkCancellation, profileEnabled, null);

    internal static Scope Enter(Action? checkCancellation, bool profileEnabled, Func<int>? clock)
    {
        var scope = new Scope(checkCancellation, profileEnabled, clock, _current);
        _current = scope;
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
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

        public void Dispose() => scope.AddStage(new ScriptStageProfile { Name = name, ElapsedMs = _stopwatch.ElapsedMilliseconds });
    }

    public sealed class Scope : IDisposable
    {
        private readonly Action? _check;
        private readonly Func<int>? _clock;
        private readonly Scope? _previous;
        private readonly Dictionary<int, long> _loops = [];
        private readonly List<ScriptStageProfile> _stages = [];
        private ExceptionDispatchInfo? _cancellation;
        private int _lastCheck;
        // Set until the first check passes and again after a check throws, so the hot path tests one flag.
        private bool _checkNow = true;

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
            _cancellation?.Throw();
            try
            {
                _check?.Invoke();
            }
            catch (Exception exception)
            {
                _cancellation = ExceptionDispatchInfo.Capture(exception);
                _checkNow = true;
                throw;
            }
            _lastCheck = now;
            _checkNow = false;
        }

        public void RecordLoop(int line)
        {
            _loops.TryGetValue(line, out var count);
            _loops[line] = count + 1;
        }

        public void AddStage(ScriptStageProfile stage) => _stages.Add(stage);

        public ScriptProfileData BuildProfile(long compileMs, long executeMs, long finalizeMs) => new()
        {
            CompileMs = compileMs,
            ExecuteMs = executeMs,
            FinalizeMs = finalizeMs,
            Loops = _loops.Count == 0 ? null
                : _loops.OrderBy(item => item.Key).Select(item => new ScriptLoopProfile { Line = item.Key, Iterations = item.Value }).ToList(),
            Stages = _stages.Count == 0 ? null : [.. _stages]
        };

        public void Dispose() => _current = _previous;
    }
}
