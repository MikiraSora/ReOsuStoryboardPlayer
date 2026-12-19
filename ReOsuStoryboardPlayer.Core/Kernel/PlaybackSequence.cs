using System;
using System.Runtime.CompilerServices;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;

namespace ReOsuStoryboardPlayer.Core.Kernel;

// A multi-key channel or loop with unambiguous segment boundaries. Keep the
// cursor local to the track so seeking and parallel object updates are safe.
internal sealed class PlaybackSequence
{
    private readonly PlaybackChannel[] keys;
    private readonly int start, end, period, before, after;
    private int cursor;
    private int cycle;
    internal bool BuiltIn { get; } = true;

    internal bool SameScale(PlaybackSequence other)
    {
        if (other == null || keys.Length != other.keys.Length || start != other.start || end != other.end ||
            period != other.period || before != other.before || after != other.after)
            return false;
        for (var i = 0; i < keys.Length; i++)
            if (!keys[i].SameScale(other.keys[i]))
                return false;
        return true;
    }

    internal ReadOnlySpan<PlaybackChannel> Keys => keys;
    internal int Start => start;
    internal int Period => period;

    internal bool IsFadeLoop(StoryboardObject obj) =>
        period > 0 && start <= obj.FrameStartTime && end >= obj.FrameEndTime &&
        keys.Length == 2 && keys[0].Type == Event.Fade && keys[1].Type == Event.Fade;

    internal bool MatchesRotation(int origin, int limit, int duration) =>
        start == origin && end == limit && period == duration && before <= 0 && after >= period &&
        keys.Length == 1 && keys[0].Type == Event.Rotate && keys[0].Start == 0 && keys[0].End == period;

    // Integer cycle offsets are exactly representable up to 2^24 ms. Outside
    // this range keep the original remainder, including on seeks and loop ends.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Wrap(float elapsed, int period, ref int cycle)
    {
        var local = elapsed - cycle;
        if (local >= 0 && local < period && elapsed < 1 << 24)
            return local;

        local = elapsed % period;
        cycle = elapsed < 1 << 24 ? (int)(elapsed - local) : 0;
        return local;
    }

    public static PlaybackSequence Compile(CommandTimeline timeline, LoopSubTimelineCommand loop = null)
    {
        if (timeline.Overlay || timeline.Count == 0 || loop is { Period: <= 0 })
            return null;
        for (var i = 1; i < timeline.Count; i++)
            if (timeline[i - 1].StartTime >= timeline[i].StartTime)
                return null;
        return new PlaybackSequence(timeline, loop);
    }

    private PlaybackSequence(CommandTimeline timeline, LoopSubTimelineCommand loop)
    {
        if (loop != null)
        {
            start = loop.StartTime;
            end = loop.EndTime;
            period = loop.Period;
            before = timeline.StartTime - 1;
            after = timeline.EndTime + 1;
        }
        var compiled = new PlaybackChannel[timeline.Count];
        var count = 0;
        for (var i = 0; i < timeline.Count; i++)
        {
            var key = new PlaybackChannel(timeline[i], false);
            if (key.Type == Event.Unknown && key.Sequence?.BuiltIn != true)
                BuiltIn = false;
            if (count == 0 || !key.RepeatsEndOf(compiled[count - 1]))
                compiled[count++] = key;
        }
        if (count != compiled.Length)
            System.Array.Resize(ref compiled, count);
        keys = compiled;
    }

    public void Apply(StoryboardObject obj, float time)
    {
        if (period != 0)
            time = time < start ? before : time > end ? after : Wrap(time - start, period, ref cycle);
        var i = cursor;
        if (keys.Length > 1)
        {
            if (i + 1 < keys.Length && keys[i + 1].Started(time))
                i++;
            if ((i > 0 && !keys[i].Started(time)) || (i + 1 < keys.Length && keys[i + 1].Started(time)))
            {
                // Loop wrap, seek or several short commands in one frame.
                var lo = 0;
                var hi = keys.Length;
                while (lo + 1 < hi)
                {
                    var mid = (lo + hi) >> 1;
                    if (keys[mid].Started(time))
                        lo = mid;
                    else
                        hi = mid;
                }
                i = lo;
            }
            cursor = i;
        }
        keys[i].Apply(obj, time);
    }
}
