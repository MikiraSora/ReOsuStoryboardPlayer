using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.Commands.Group;

namespace ReOsuStoryboardPlayer.Core.Kernel;

/// <summary>Playback index for storyboards whose command timelines are fixed after loading.</summary>
internal sealed class StoryboardFrameUpdater
{
    private readonly struct Track(StoryboardObject obj, int first, int length, string[] frames, int motion, uint initial)
    {
        public readonly StoryboardObject Object = obj;
        public readonly int First = first;
        public readonly int Length = length;
        public readonly string[] Frames = frames;
        public readonly int Motion = motion;
        public readonly uint Initial = initial;
    }

    private readonly record struct Motion(int Start, int End, int Period, int Step, int Offset);

    // Interleaved coordinates avoid chasing two command objects for every particle.
    private readonly struct Key(MoveXCommand x, MoveYCommand y)
    {
        private readonly float x0 = x.StartValue, dx = x.EndValue - x.StartValue;
        private readonly float y0 = y.StartValue, dy = y.EndValue - y.StartValue;
        private readonly EasingTypes easeX = x.Easing, easeY = y.Easing;
#if DEBUG
        private readonly MoveXCommand commandX = x;
        private readonly MoveYCommand commandY = y;
#endif

        public void Apply(StoryboardObject obj, float progress)
        {
            obj.Postion.X = x0 + dx * Ease(easeX, progress);
            obj.Postion.Y = y0 + dy * Ease(easeY, progress);
#if DEBUG
            obj.MarkCommandExecuted(commandX);
            obj.MarkCommandExecuted(commandY);
#endif
        }

        private static float Ease(EasingTypes easing, float progress) =>
            progress is <= 0 or >= 1 ? progress : easing switch
            {
                EasingTypes.None => progress,
                EasingTypes.In or EasingTypes.InQuad => progress * progress,
                // Preserve the double intermediate used by Interpolation.ApplyEasing.
                EasingTypes.Out or EasingTypes.OutQuad => (float)(progress * (2d - progress)),
                _ => (float)Interpolation.ApplyEasing(easing, progress)
            };
    }

    private readonly List<Motion> motions = new();
    private readonly List<Key> keys = new();

    // The track index is its rank in Z order. Start events precede end events at
    // the same time so that both endpoints, including zero-duration sprites, are visible.
    private readonly record struct Boundary(float Time, int Track, bool Start);
    private readonly Boundary[] boundaries;
    private readonly ulong[] activeBits;
    private int nextBoundary;

    private readonly StoryboardUpdater owner;
    private readonly Track[] tracks;
    private readonly int[] active;
    private readonly PlaybackChannel[] channels;
    private readonly ParallelOptions parallelOptions = new();
    private readonly Action<int> updateTrack;
    private float time = float.NegativeInfinity;

    internal StoryboardFrameUpdater(StoryboardUpdater owner)
    {
        this.owner = owner;
        var ordered = owner.StoryboardObjectList.ToArray();
        Array.Sort(ordered, static (a, b) => a.Z.CompareTo(b.Z));
        tracks = new Track[ordered.Length];
        active = new int[ordered.Length];
        activeBits = new ulong[(ordered.Length + 63) / 64];
        boundaries = new Boundary[ordered.Length * 2];
        updateTrack = UpdateTrack;
        var frameCache = new Dictionary<(string, string, int), string[]>();
        var entries = new List<PlaybackChannel>();
        for (var i = 0; i < ordered.Length; i++)
        {
            var obj = ordered[i];
            boundaries[2 * i] = new Boundary(obj.FrameStartTime, i, true);
            boundaries[2 * i + 1] = new Boundary(obj.FrameEndTime, i, false);
            var first = entries.Count;
            var motion = PrepareMotion(obj);
            // Flatten in event order. Short, non-overlapping channels can be
            // picked directly. Core dispatches loops via their sub-timelines.
            foreach (var (type, timeline) in obj.CommandMap)
            {
                if (type == Event.Loop || timeline.Count == 0 ||
                    (motion >= 0 && type is Event.MoveX or Event.MoveY))
                    continue;
                if (timeline.Count == 1)
                    entries.Add(new PlaybackChannel(timeline[0], false));
                else if (timeline.Count == 2 && !timeline.Overlay && timeline[0].StartTime < timeline[1].StartTime)
                {
                    entries.Add(new PlaybackChannel(timeline[0], true));
                    entries.Add(new PlaybackChannel(timeline[1], false));
                }
                else
                    entries.Add(new PlaybackChannel(timeline));
            }

            string[] frames = null;
            if (obj.GetType() == typeof(StoryboardAnimation) && obj is StoryboardAnimation { FrameCount: > 0 } animation)
            {
                var key = (animation.FrameBaseImagePath, animation.FrameFileExtension, animation.FrameCount);
                if (!frameCache.TryGetValue(key, out frames))
                {
                    frameCache[key] = frames = new string[animation.FrameCount];
                    for (var j = 0; j < frames.Length; j++)
                        frames[j] = animation.GetFramePath(j);
                }
            }
            var initial = FoldConstants(obj, entries, first);
            tracks[i] = new Track(obj, first, entries.Count - first, frames, motion, initial);
        }
        channels = entries.ToArray();
        Array.Sort(boundaries, static (a, b) =>
        {
            var order = a.Time.CompareTo(b.Time);
            return order != 0 ? order : b.Start.CompareTo(a.Start);
        });
    }

    // An object's activation and backward seeks both run ResetTransform. Evaluate
    // independent constants there and keep the source commands intact. The mask
    // only contains built-in events (Move through VectorScale).
    private static uint FoldConstants(StoryboardObject obj, List<PlaybackChannel> entries, int first)
    {
        if (obj.GetType() != typeof(StoryboardObject))
            return 0;
        uint mask = 0;
        for (var j = first; j < entries.Count; j++)
        {
            var ch = entries[j];
            // A custom command or a complex timeline could write another channel.
            if (ch.Type == Event.Unknown)
                return 0;
            if (!ch.HasNext && (j == first || !entries[j - 1].HasNext) && ch.CanInitializeOnce(obj))
                mask |= 1u << (int)ch.Type;
        }
        if (mask == 0)
            return 0;
        var target = first;
        for (var j = first; j < entries.Count; j++)
            if ((mask & (1u << (int)entries[j].Type)) == 0)
                entries[target++] = entries[j];
        entries.RemoveRange(target, entries.Count - target);
        return mask;
    }

    // Dense particle systems often animate X and Y on the same evenly spaced loop.
    // Index both axes with one clock calculation and keep Core's easing and interpolation.
    private int PrepareMotion(StoryboardObject obj)
    {
        var map = obj.CommandMap;
        if (!map.TryGetValue(Event.Loop, out var loops) || loops.Count != 1 ||
            loops[0] is not LoopCommand loop || loop.CostTime <= 0 ||
            !map.TryGetValue(Event.MoveX, out var mx) || mx.Count != 1 || mx[0] is not LoopSubTimelineCommand ||
            !map.TryGetValue(Event.MoveY, out var my) || my.Count != 1 || my[0] is not LoopSubTimelineCommand ||
            mx[0].StartTime != loop.StartTime || my[0].StartTime != loop.StartTime ||
            mx[0].EndTime != loop.EndTime || my[0].EndTime != loop.EndTime ||
            !loop.SubCommands.TryGetValue(Event.MoveX, out var xs) || xs.Count == 0 ||
            !loop.SubCommands.TryGetValue(Event.MoveY, out var ys) || xs.Count != ys.Count)
            return -1;

        var step = loop.CostTime / xs.Count;
        if (step == 0 || step * xs.Count != loop.CostTime)
            return -1;
        for (var i = 0; i < xs.Count; i++)
        {
            if (xs[i] is not MoveXCommand x || ys[i] is not MoveYCommand y ||
                x.GetType() != typeof(MoveXCommand) || y.GetType() != typeof(MoveYCommand) ||
                x.StartTime != i * step || x.EndTime != (i + 1) * step ||
                y.StartTime != x.StartTime || y.EndTime != x.EndTime)
                return -1;
        }

        motions.Add(new Motion(mx[0].StartTime, mx[0].EndTime, loop.CostTime, step, keys.Count));
        for (var i = 0; i < xs.Count; i++)
            keys.Add(new Key((MoveXCommand)xs[i], (MoveYCommand)ys[i]));
        return motions.Count - 1;
    }

    private StoryboardSprite[] output;

    internal void Update(float currentTime, StoryboardFrame frame)
    {
        SelectActive(currentTime);
        time = currentTime;
        var count = owner.UpdatingStoryboardObjects.Count;
        frame?.Prepare(count);
        output = frame?.Buffer;
        try
        {
            UpdateActive(count);
        }
        finally
        {
            output = null;
        }
    }

    private void UpdateActive(int count)
    {
        if (Setting.UpdateThreadCount > 1 && Setting.ParallelUpdateObjectsLimitCount > 0 &&
            count >= Setting.ParallelUpdateObjectsLimitCount)
        {
            parallelOptions.MaxDegreeOfParallelism = Setting.UpdateThreadCount;
            Parallel.For(0, count, parallelOptions, updateTrack);
        }
        else
        {
            for (var i = 0; i < count; i++)
                UpdateTrack(i);
        }
    }

    private void SelectActive(float currentTime)
    {
        var objects = owner.UpdatingStoryboardObjects;
        var changed = currentTime < time;
        if (changed)
        {
            foreach (var obj in objects)
                obj.CurrentUpdater = null;
            Array.Clear(activeBits);
            nextBoundary = 0;
        }

        while (nextBoundary < boundaries.Length)
        {
            ref readonly var edge = ref boundaries[nextBoundary];
            if (edge.Time > currentTime || (!edge.Start && edge.Time == currentTime))
                break;
            nextBoundary++;
            var index = edge.Track;
            ref var word = ref activeBits[index >> 6];
            var bit = 1UL << (index & 63);
            if (edge.Start)
            {
                var obj = tracks[index].Object;
                if (obj.FrameEndTime < currentTime)
                    continue; // The seek skipped this sprite entirely.
                obj.ResetTransform();
                obj.CurrentUpdater = owner;
                for (var bits = tracks[index].Initial; bits != 0; bits &= bits - 1)
                    obj.CommandMap[(Event)BitOperations.TrailingZeroCount(bits)][0].Execute(obj, currentTime);
                word |= bit;
            }
            else
            {
                if ((word & bit) == 0)
                    continue;
                tracks[index].Object.CurrentUpdater = null;
                word &= ~bit;
            }
            changed = true;
        }

        if (!changed)
            return;

        objects.Clear();
        for (var i = 0; i < activeBits.Length; i++)
        {
            for (var bits = activeBits[i]; bits != 0; bits &= bits - 1)
            {
                var index = i * 64 + BitOperations.TrailingZeroCount(bits);
                active[objects.Count] = index;
                objects.Add(tracks[index].Object);
            }
        }
    }

    private void UpdateTrack(int index)
    {
        ref readonly var track = ref tracks[active[index]];
        var obj = track.Object;
        if (obj.GetType() != typeof(StoryboardObject) && track.Frames == null)
        {
            obj.Update(time);
            if (output != null)
                output[index] = new StoryboardSprite(obj);
            return;
        }

#if DEBUG
        obj.ClearExecutedCommands();
        for (var bits = track.Initial; bits != 0; bits &= bits - 1)
            obj.MarkCommandExecuted(obj.CommandMap[(Event)BitOperations.TrailingZeroCount(bits)][0]);
#endif
        var sequence = channels.AsSpan(track.First, track.Length);
        for (var i = 0; i < sequence.Length; i++)
        {
            ref readonly var channel = ref sequence[i];
            if (channel.HasNext)
            {
                ref readonly var next = ref sequence[++i];
                if (next.Started(time))
                {
                    next.Apply(obj, time);
                    continue;
                }
            }
            channel.Apply(obj, time);
        }

        if (track.Motion >= 0)
        {
            var motion = motions[track.Motion];
            // At the exact loop endpoint Core wraps to zero. Later frames hold the final position.
            var local = time < motion.Start ? 0 : time > motion.End ? motion.Period : (time - motion.Start) % motion.Period;
            var i = Math.Min((int)local, motion.Period - 1) / motion.Step;
            var progress = (local - i * motion.Step) / motion.Step;
            keys[motion.Offset + i].Apply(obj, progress);
        }

        obj.UpdateVisibility();
        if (track.Frames != null)
            ((StoryboardAnimation)obj).UpdateFrame(time, track.Frames);
        if (output != null)
            output[index] = new StoryboardSprite(obj);
    }
}
