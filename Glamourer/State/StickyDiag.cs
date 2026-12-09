// Added by VierAI (2026) for Glamourer (VierAI-fied); see MODIFICATIONS.md.
using System.Diagnostics;
using Glamourer.Designs;
using Penumbra.GameData.Actors;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;

namespace Glamourer.State;

/// <summary>
/// Temporary diagnostics (1.7.1.307): Information-level traces of BustSize writes and sticky capture/reapply.
/// Grep dalamud.log for the prefix [StickyDiag]. Lines carry #seq, frame, and ms since the last create mark.
/// Everything is gated by <see cref="Enabled"/> (sticky outfit on AND Configuration.StickyDiagnostics),
/// and <see cref="Info"/> builds its message lazily (interpolated string handler), so nothing is allocated when disabled.
/// No set names, design names or character names are ever logged; only indices, jobs and gearset numbers.
/// </summary>
internal static class StickyDiag
{
    public const string Prefix = "[StickyDiag]";

    private readonly record struct Ctx(string Label, string? Why, bool RespectManual, bool JobChange);

    [ThreadStatic]
    private static List<Ctx>? _stack;

    private static int  _seq;
    private static int  _frame;
    private static long _t0;

    /// <summary> True only while sticky outfit is active and the diagnostics flag is on. Updated once per frame. </summary>
    public static volatile bool Enabled;

    /// <summary> The local player, updated once per frame while enabled. Diagnostics are only written for this actor's state. </summary>
    public static ActorIdentifier LocalPlayer
    {
        get
        {
            lock (_localLock)
                return _localPlayer;
        }
        set
        {
            lock (_localLock)
                _localPlayer = value;
        }
    }

    private static readonly object _localLock = new();
    private static          ActorIdentifier _localPlayer = ActorIdentifier.Invalid;

    private static bool IsLocal(ActorState state)
        => state.Identifier.Type is IdentifierType.Player && state.Identifier.Equals(LocalPlayer);

    /// <summary>
    /// Diagnostics only (StickyDiagnostics): a user-manual stain on an equipment slot was set to "no dye" by something. Logs the slot, old and new stain
    /// and a short method-name-only call chain so the writer can be identified. Only runs while sticky is active, and only for the local player.
    /// </summary>
    public static void ManualStainCleared(ActorState state, EquipSlot slot, StainIds old, StainIds now, StateSource source)
    {
        if (!Enabled || now != StainIds.None || old == StainIds.None || source is not (StateSource.Manual or StateSource.Pending)
         || !IsLocal(state))
            return;

        var frames = new StackTrace(1, false).GetFrames();
        var sb     = new System.Text.StringBuilder();
        var count  = 0;
        foreach (var frame in frames)
        {
            var method = frame.GetMethod();
            if (method?.DeclaringType is not { } type)
                continue;

            if (sb.Length > 0)
                sb.Append(" < ");
            sb.Append(type.Name).Append('.').Append(method.Name);
            if (++count >= 8)
                break;
        }

        Glamourer.Log.Information(
            $"[StickyOutfit] manual stain cleared {slot} {old.Stain1.Id}/{old.Stain2.Id}->0/0 source={source} chain={sb}");
    }

    public static void Tick()
        => _frame++;

    /// <summary> Start a timing interval (call at the beginning of a character-create / zone). </summary>
    public static void Mark(string reason)
    {
        if (!Enabled)
            return;

        _t0 = Stopwatch.GetTimestamp();
        Info($"begin {reason}");
    }

    private static string Stamp()
    {
        var seq = Interlocked.Increment(ref _seq);
        var ms  = _t0 == 0 ? 0 : (Stopwatch.GetTimestamp() - _t0) * 1000.0 / Stopwatch.Frequency;
        return $"#{seq} f={_frame} t+{ms:F2}ms";
    }

    /// <summary> Push a context. Returns whether anything was pushed; pass that to <see cref="Pop"/>. Allocation-free when disabled. </summary>
    public static bool Push(string label, string? why = null, bool respectManual = false, bool jobChange = false)
    {
        if (!Enabled)
            return false;

        (_stack ??= []).Add(new Ctx(label, why, respectManual, jobChange));
        return true;
    }

    public static void Pop(bool pushed)
    {
        if (pushed && _stack is { Count: > 0 })
            _stack.RemoveAt(_stack.Count - 1);
    }

    private static string CurrentPath()
    {
        if (_stack is not { Count: > 0 })
            return string.Empty;

        var ctx = _stack[^1];
        return ctx.Why is null
            ? ctx.Label
            : $"{ctx.Label} why={ctx.Why} respectManual={ctx.RespectManual} jobChange={ctx.JobChange}";
    }

    public static string SourcePath(StateSource source)
        => source switch
        {
            StateSource.Manual or StateSource.Pending                               => "manual/UI",
            StateSource.Fixed                                                       => "automation",
            StateSource.IpcFixed or StateSource.IpcManual or StateSource.IpcPending => "IPC",
            StateSource.Game                                                        => "game",
            _                                                                       => source.ToString(),
        };

    public static void Bust(ActorState state, CustomizeValue oldValue, CustomizeValue newValue, StateSource source, string? path = null)
    {
        if (!Enabled || oldValue.Value == newValue.Value || !IsLocal(state))
            return;

        var ctx   = CurrentPath();
        var where = ctx.Length is 0 ? path ?? SourcePath(source) : path is null ? ctx : $"{ctx}; {path}";
        Glamourer.Log.Information($"{Prefix} {Stamp()} BustSize {oldValue.Value}->{newValue.Value} source={source} path={where}");
    }

    /// <summary> Interpolated-string handler: when diagnostics are off, no hole is evaluated and no string is built. </summary>
    [System.Runtime.CompilerServices.InterpolatedStringHandler]
    public ref struct InfoHandler
    {
        private System.Runtime.CompilerServices.DefaultInterpolatedStringHandler _inner;
        private readonly bool                                                    _on;

        public InfoHandler(int literalLength, int formattedCount, out bool shouldAppend)
        {
            _on          = Enabled;
            shouldAppend = _on;
            _inner       = _on ? new System.Runtime.CompilerServices.DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
        }

        public void AppendLiteral(string value)
        {
            if (_on)
                _inner.AppendLiteral(value);
        }

        public void AppendFormatted<T>(T value)
        {
            if (_on)
                _inner.AppendFormatted(value);
        }

        public void AppendFormatted<T>(T value, string? format)
        {
            if (_on)
                _inner.AppendFormatted(value, format);
        }

        internal string Finish()
            => _on ? _inner.ToStringAndClear() : string.Empty;
    }

    public static void Info(InfoHandler message)
    {
        if (Enabled)
            Glamourer.Log.Information($"{Prefix} {Stamp()} {message.Finish()}");
    }
}
