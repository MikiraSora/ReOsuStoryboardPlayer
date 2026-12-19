using System;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.PrimitiveValue;

namespace ReOsuStoryboardPlayer.Core.Kernel;

internal readonly partial struct PlaybackChannel
{
    private PlaybackChannel(Event type, int start, int end, Vector origin, Vector delta)
    {
        this.type = type;
        this.start = start;
        this.end = end;
        this.origin = origin;
        this.delta = delta;
    }

    // A hold that repeats the preceding endpoint changes neither the value in
    // the gap nor the value at the next key. Compare the actual rounded result.
    internal bool RepeatsEndOf(in PlaybackChannel previous)
    {
        if (type != previous.type || start < previous.end || easing != EasingTypes.None)
            return false;
        if (type == Event.Color)
            return from.Equals(to) && from.Equals(previous.to);
        if (type is not (Event.Move or Event.MoveX or Event.MoveY or Event.Rotate or
            Event.Scale or Event.VectorScale or Event.Fade) || !FixedValue)
            return false;
        return SameBits(origin.X + delta.X, previous.origin.X + previous.delta.X) &&
               SameBits(origin.Y + delta.Y, previous.origin.Y + previous.delta.Y);

        static bool SameBits(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);
    }

    // Never rewrite the editable commands. Collapse only lines for which the
    // piecewise and combined float expressions have identical rounding.
    private static bool TryMerge(CommandTimeline timeline, out PlaybackChannel merged)
    {
        merged = default;
        if (timeline.Overlay || timeline.Count < 3 || timeline[0] is not ValueCommand { Easing: EasingTypes.None })
            return false;
        var first = new PlaybackChannel(timeline[0], false);
        if (first.type is not (Event.Move or Event.MoveX or Event.MoveY or Event.Rotate or
            Event.Scale or Event.VectorScale or Event.Fade))
            return false;
        var start = first.start;
        var end = timeline[timeline.Count - 1].EndTime;
        if (start < 1 || end > 1 << 23 || end <= start)
            return false;

        var last = EndValue(timeline[timeline.Count - 1]);
        var delta = last - first.origin;
        var duration = end - start;
        var constant = delta.X == 0 && delta.Y == 0;
        if (!constant && (!int.IsPow2(duration) || !ExactAxis(first.origin.X, delta.X, duration) ||
                          !ExactAxis(first.origin.Y, delta.Y, duration)))
            return false;
        var previous = start;
        for (var i = 0; i < timeline.Count; i++)
        {
            var cmd = timeline[i];
            if (cmd.GetType() != timeline[0].GetType() || ((ValueCommand)cmd).Easing != EasingTypes.None ||
                cmd.StartTime != previous || cmd.EndTime <= previous || cmd.EndTime > end ||
                (!constant && !int.IsPow2(cmd.EndTime - previous)))
                return false;
            var origin = new PlaybackChannel(cmd, false).origin;
            if (!OnLine(origin, previous) || !OnLine(EndValue(cmd), cmd.EndTime))
                return false;
            previous = cmd.EndTime;
        }
        merged = new PlaybackChannel(first.type, start, end, first.origin, delta);
        return true;

        bool OnLine(Vector value, int time) =>
            value.X == first.origin.X + (double)delta.X * (time - start) / duration &&
            value.Y == first.origin.Y + (double)delta.Y * (time - start) / duration;

        static Vector EndValue(Command command) => command switch
        {
            FloatValueCommand f => new Vector(f.EndValue, 0),
            VectorValueCommand v => v.EndValue,
            _ => default
        };

        // With positive, exactly representable millisecond boundaries, subtracting
        // the start from an interior timestamp is exact. Restrict both clock and
        // slope to powers of two so only the final addition rounds.
        static bool ExactAxis(float origin, float delta, int duration)
        {
            if (delta == 0)
                return true;
            var slope = MathF.Abs(delta) / duration;
            var units = origin / slope;
            return float.IsPow2(slope) && slope >= 1f / (1 << 20) && slope <= 1 << 20 &&
                   MathF.Abs(units) <= 1 << 23 && units == MathF.Truncate(units);
        }
    }
}
