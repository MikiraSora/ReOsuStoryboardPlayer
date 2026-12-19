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

    internal bool TryRotation(int origin, int limit, int duration, out PlaybackChannel key)
    {
        key = keys[0];
        return start == origin && end == limit && period == duration && period < int.MaxValue &&
               keys.Length == 1 && key.Type == Event.Rotate && key.Linear && key.Start == 0 && key.End == period;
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
            time = time < start ? before : time > end ? after : (time - start) % period;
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
