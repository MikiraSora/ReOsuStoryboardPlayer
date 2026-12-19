using System.Runtime.CompilerServices;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.PrimitiveValue;

namespace ReOsuStoryboardPlayer.Core.Kernel;

// Most channels contain one value or a pair (fade in/out). Copy their values once
// so that evaluation walks adjacent data instead of following command references.
internal readonly partial struct PlaybackChannel
{
    // A fallback needs either a timeline or one command. The compiled color
    // endpoints use the space saved by keeping only one reference.
    private readonly object source;
    private readonly ByteVec4 from, to;
    private readonly int start, end;
    private readonly Event type;
    private readonly EasingTypes easing;
    private readonly Vector origin, delta;
    public readonly bool HasNext;

    public PlaybackChannel(CommandTimeline timeline)
    {
#if DEBUG
        source = timeline;
#else
        if (TryMerge(timeline, out var merged))
        {
            this = merged;
            return;
        }
        source = timeline.Overlay
            ? new Overlay(timeline)
            : PlaybackSequence.Compile(timeline) ?? (object)timeline;
#endif
        type = Event.Unknown;
    }

    public PlaybackChannel(Command cmd, bool hasNext)
    {
        source = cmd;
        start = cmd.StartTime;
        end = cmd.EndTime;
        HasNext = hasNext;
        var kind = cmd.GetType();
        if (cmd is FloatValueCommand f && (kind == typeof(FadeCommand) || kind == typeof(ScaleCommand) ||
            kind == typeof(RotateCommand) || kind == typeof(MoveXCommand) || kind == typeof(MoveYCommand)))
        {
            type = cmd.Event;
            easing = f.Easing;
            origin.X = f.StartValue;
            delta.X = f.EndValue - f.StartValue;
        }
        else if (cmd is VectorValueCommand v && (kind == typeof(MoveCommand) || kind == typeof(VectorScaleCommand)))
        {
            type = cmd.Event;
            easing = v.Easing;
            origin = v.StartValue;
            delta = v.EndValue - v.StartValue;
        }
        else if (kind == typeof(AdditiveBlendCommand))
            type = Event.AdditiveBlend;
        else if (kind == typeof(ColorCommand))
        {
            type = Event.Color;
            var c = (ColorCommand)cmd;
            easing = c.Easing;
            from = c.StartValue;
            to = c.EndValue;
        }
        else
        {
            type = Event.Unknown;
#if !DEBUG
            if (cmd is LoopSubTimelineCommand loop)
                source = PlaybackSequence.Compile(loop.Timeline, loop) ?? (object)cmd;
#endif
        }
    }

    public Event Type => type;

    public bool CanInitializeOnce(StoryboardObject obj) => type switch
    {
        Event.AdditiveBlend => start == end || (start <= obj.FrameStartTime && end >= obj.FrameEndTime),
        Event.Color => easing == EasingTypes.None && from.Equals(to),
        Event.Move => FixedValue && !obj.CommandMap.ContainsKey(Event.MoveX) && !obj.CommandMap.ContainsKey(Event.MoveY),
        Event.Scale => FixedValue && !obj.CommandMap.ContainsKey(Event.VectorScale),
        Event.VectorScale => FixedValue && !obj.CommandMap.ContainsKey(Event.Scale),
        Event.Fade or Event.Rotate => FixedValue,
        _ => false,
    };

    private bool FixedValue => easing == EasingTypes.None && delta.X == 0 && delta.Y == 0;

    public int Start => start;
    public int End => end;
    public EasingTypes Easing => easing;
    public float StartValue => origin.X;
    public float Change => delta.X;
    public PlaybackSequence Sequence => source as PlaybackSequence;
    public bool Instant => start == end;
    public ByteVec4 StartColor => from;
    public ByteVec4 EndColor => to;
    public bool SameClock(in PlaybackChannel other) =>
        type == other.type && start == other.start && end == other.end && easing == other.easing &&
        HasNext == other.HasNext;
    public bool SameFade(in PlaybackChannel other) =>
        SameClock(other) && origin.X == other.origin.X && delta.X == other.delta.X;

    // A shared scale must write both components on every call. Reject fallback
    // commands and compare the compiled floats exactly, including signed zero.
    public bool SameScale(in PlaybackChannel other)
    {
        if (!SameClock(other))
            return false;
        if (type is Event.Scale or Event.VectorScale)
            return Unsafe.BitCast<Vector, long>(origin) == Unsafe.BitCast<Vector, long>(other.origin) &&
                   Unsafe.BitCast<Vector, long>(delta) == Unsafe.BitCast<Vector, long>(other.delta);
        return Sequence is { } sequence && sequence.SameScale(other.Sequence);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float Progress(float time) => ValueCommand.Progress(time, start, end, easing);
    public bool Started(float time) => time >= start;

    // Only a start or an end can change the selected command. Keep the open
    // interval around the last sample so seeks and exact ties remain correct.
    private sealed class Overlay(CommandTimeline timeline)
    {
        private float lower, upper;
        private Command selected;

        public Command Pick(float time) =>
            time > lower && time < upper ? selected : Refresh(time);

        private Command Refresh(float time)
        {
            // Before the first start and after the whole timeline Core
            // chooses the first and last commands respectively.
            if (time < timeline.StartTime || time > timeline.EndTime)
            {
                lower = time < timeline.StartTime ? float.NegativeInfinity :
                    System.Math.Max(timeline.StartTime, timeline.EndTime);
                upper = time < timeline.StartTime ? timeline.StartTime : float.PositiveInfinity;
                return selected = timeline.PickCommandOverlay(time);
            }

            // Locate the latest start. Exact starts can tie an earlier
            // command across a gap, so defer them to the original picker.
            var lo = 0;
            var hi = timeline.Count;
            while (lo + 1 < hi)
            {
                var mid = (lo + hi) >> 1;
                if (time >= timeline[mid].StartTime)
                    lo = mid;
                else
                    hi = mid;
            }
            var key = timeline[lo];
            if (time == key.StartTime || float.IsNaN(time))
                return timeline.PickCommandOverlay(time);

            // In a gap the preceding key holds its value. A nested command
            // can end before an earlier one, restoring the earlier command.
            lower = key.StartTime;
            upper = hi < timeline.Count
                ? System.Math.Min(timeline[hi].StartTime, timeline.EndTime)
                : timeline.EndTime;
            for (var i = lo; i >= 0; i--)
            {
                var candidate = timeline[i];
                if (time <= candidate.EndTime)
                {
                    upper = System.Math.Min(upper, candidate.EndTime);
                    return selected = candidate;
                }
                lower = System.Math.Max(lower, candidate.EndTime);
            }
            return selected = key;
        }
    }

    private void ApplyFallback(StoryboardObject obj, float time)
    {
        if (source is PlaybackSequence sequence)
        {
            sequence.Apply(obj, time);
            return;
        }
        var selected = source switch
        {
            Overlay overlay => overlay.Pick(time),
            Command cmd => cmd,
            _ => ((CommandTimeline)source).PickCommand(time)
        };
        if (selected != null)
            obj.ExecuteCommand(selected, time);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Apply(StoryboardObject obj, float time)
    {
        if (type == Event.Unknown)
        {
            ApplyFallback(obj, time);
            return;
        }
#if DEBUG
        obj.MarkCommandExecuted((Command)source);
#endif
        if (type == Event.AdditiveBlend)
        {
            obj.IsAdditive = start == end || (time >= start && time <= end);
            return;
        }
        var progress = Progress(time);
        switch (type)
        {
            case Event.Move: obj.Postion = origin + delta * progress; break;
            case Event.Fade: obj.Color.W = (byte)((origin.X + delta.X * progress) * 255); break;
            case Event.Scale: obj.Scale.X = obj.Scale.Y = origin.X + delta.X * progress; break;
            case Event.Rotate: obj.Rotate = origin.X + delta.X * progress; break;
            case Event.MoveX: obj.Postion.X = origin.X + delta.X * progress; break;
            case Event.MoveY: obj.Postion.Y = origin.X + delta.X * progress; break;
            case Event.VectorScale: obj.Scale = origin + delta * progress; break;
            case Event.Color:
                var rgb = ColorCommand.Interpolate(from, to, progress);
                rgb.W = obj.Color.W;
                obj.Color = rgb;
                break;
        }
    }
}
