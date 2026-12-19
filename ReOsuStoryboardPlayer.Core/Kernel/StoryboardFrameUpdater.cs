using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;

namespace ReOsuStoryboardPlayer.Core.Kernel;

/// <summary>Playback index for storyboards whose command timelines are fixed after loading.</summary>
internal sealed partial class StoryboardFrameUpdater
{
    private readonly struct Track(StoryboardObject obj, int first, int length, string[] frames, int motion, uint initial)
    {
        public readonly StoryboardObject Object = obj;
        public bool Dynamic => Length < 0;
        public readonly int First = first;
        public readonly int Length = !obj.ContainTrigger && CanCompile(obj, frames) ? length : -1;
        public readonly string[] Frames = frames;
        public readonly int Motion = motion;
        public readonly uint Initial = initial;

        // Once scaled, the built-in background delegates directly to the normal
        // command timelines. Uninitialized backgrounds and overrides still need Update.
        private static bool CanCompile(StoryboardObject obj, string[] frames) =>
            obj.GetType() == typeof(StoryboardObject) || frames != null ||
            (obj.GetType() == typeof(StoryboardBackgroundObject) && ((StoryboardBackgroundObject)obj).IsScaleAdjusted);
    }

    private struct Motion(int start, int end, int period, int step, int offset)
    {
        private int segmentStart;
        private int segment;

        public bool TryRotation(PlaybackSequence sequence, out PlaybackChannel rotation) =>
            sequence.TryRotation(start, end, period, out rotation);

        public int Period => period;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Sample(float time, out float progress, out float wrapped)
        {
            if (time < start)
            {
                progress = 0;
                wrapped = 0;
                return offset;
            }

            // Keep subtracting the loop origin before the segment offset. Changing
            // the order of the subtractions can round fractional timestamps differently.
            var elapsed = time - start;
            var cacheable = time <= end && period <= 1 << 24 && elapsed < 1 << 24;
            var local = elapsed - segmentStart;
            if (cacheable && local >= 0 && local < step)
            {
                progress = local / step;
                // This is the same integer cycle offset used by elapsed % period.
                wrapped = elapsed - (segmentStart - segment * step);
                return offset + segment;
            }

            return SampleSegment(time, elapsed, cacheable, out progress, out wrapped);
        }

        private int SampleSegment(float time, float elapsed, bool cacheable, out float progress, out float wrapped)
        {
            // At the exact end the loop wraps. Use the full calculation on jumps
            // or when integer millisecond offsets no longer fit exactly in a float.
            wrapped = time > end ? period : elapsed % period;
            var index = Math.Min((int)wrapped, period - 1) / step;
            var within = wrapped - index * step;
            if (cacheable)
            {
                segmentStart = (int)(elapsed - within);
                segment = index;
            }
            progress = within / step;
            return offset + index;
        }
    }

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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Apply(StoryboardObject obj, float progress)
        {
            obj.Postion.X = x0 + dx * Ease(easeX, progress);
            obj.Postion.Y = y0 + dy * Ease(easeY, progress);
#if DEBUG
            obj.MarkCommandExecuted(commandX);
            obj.MarkCommandExecuted(commandY);
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
    private readonly Dictionary<StoryboardObject, int> mixedIndices;
    private readonly List<int> activeDynamic;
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
        if (Array.Exists(ordered, static obj => obj.ContainTrigger))
            mixedIndices = new Dictionary<StoryboardObject, int>(ordered.Length, ReferenceEqualityComparer.Instance);
        else
        {
            activeBits = new ulong[(ordered.Length + 63) / 64];
            boundaries = new Boundary[ordered.Length * 2];
        }
        updateTrack = UpdateTrack;
        var frameCache = new Dictionary<(string, string, int), string[]>();
        var entries = new List<PlaybackChannel>();
        for (var i = 0; i < ordered.Length; i++)
        {
            var obj = ordered[i];
            if (mixedIndices != null)
            {
                mixedIndices[obj] = i;
                if (obj.ContainTrigger)
                {
                    tracks[i] = new Track(obj, 0, 0, null, -1, 0);
                    continue;
                }
            }
            else
            {
                boundaries[2 * i] = new Boundary(obj.FrameStartTime, i, true);
                boundaries[2 * i + 1] = new Boundary(obj.FrameEndTime, i, false);
            }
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
            var initial = mixedIndices == null ? FoldConstants(obj, entries, first) : 0;
            tracks[i] = new Track(obj, first, entries.Count - first, frames, motion, initial);
        }
        channels = entries.ToArray();
        if (mixedIndices != null)
        {
            // A bitmap represents unique Z ranks. Preserve the original sort for ties
            // and for ranks whose subtraction can overflow the dynamic comparer.
            if ((long)ordered[^1].Z - ordered[0].Z > int.MaxValue)
                return;
            var ends = new List<Boundary>(ordered.Length);
            for (var i = 0; i < ordered.Length; i++)
            {
                if (i > 0 && ordered[i - 1].Z == ordered[i].Z)
                    return;
                if (!tracks[i].Dynamic)
                    ends.Add(new Boundary(ordered[i].FrameEndTime, i, false));
            }
            boundaries = ends.ToArray();
            activeBits = new ulong[(ordered.Length + 63) / 64];
            activeDynamic = new List<int>();
        }
        batches = BuildBatches();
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
        // Independent rotation/scale loops don't prevent pairing the two axes.
        if (!map.TryGetValue(Event.MoveX, out var mx) || mx.Count != 1 || mx[0] is not LoopSubTimelineCommand xLoop ||
            !map.TryGetValue(Event.MoveY, out var my) || my.Count != 1 || my[0] is not LoopSubTimelineCommand yLoop ||
            !ReferenceEquals(xLoop.Loop, yLoop.Loop) || xLoop.Period <= 0 || xLoop.Period != yLoop.Period ||
            xLoop.StartTime != yLoop.StartTime || xLoop.EndTime != yLoop.EndTime)
            return -1;
        var xs = xLoop.Timeline;
        var ys = yLoop.Timeline;
        if (xs.Count == 0 || xs.Count != ys.Count)
            return -1;

        var step = xLoop.Period / xs.Count;
        if (step == 0 || step * xs.Count != xLoop.Period)
            return -1;
        for (var i = 0; i < xs.Count; i++)
        {
            if (xs[i] is not MoveXCommand x || ys[i] is not MoveYCommand y ||
                x.GetType() != typeof(MoveXCommand) || y.GetType() != typeof(MoveYCommand) ||
                x.StartTime != i * step || x.EndTime != (i + 1) * step ||
                y.StartTime != x.StartTime || y.EndTime != x.EndTime)
                return -1;
        }

        motions.Add(new Motion(mx[0].StartTime, mx[0].EndTime, xLoop.Period, step, keys.Count));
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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void UpdateActive(int count)
    {
        if (Setting.UpdateThreadCount > 1 && Setting.ParallelUpdateObjectsLimitCount > 0 &&
            count >= Setting.ParallelUpdateObjectsLimitCount)
        {
            parallelOptions.MaxDegreeOfParallelism = Setting.UpdateThreadCount;
            Parallel.For(0, count, parallelOptions, updateTrack);
        }
        else if (batches != null)
        {
            for (var i = 0; i < count;)
            {
                var batch = batches[active[i]];
                if (batch == null)
                    UpdateTrack(i++);
                else
                    i = batch.Update(this, i, count);
            }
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
        if (activeBits == null)
        {
            if (owner.SelectDynamic(currentTime))
                for (var i = 0; i < objects.Count; i++)
                    active[i] = mixedIndices[objects[i]];
            return;
        }

        var rewind = activeDynamic != null ? owner.BeginDynamic(currentTime) : currentTime < time;
        var firstChanged = rewind ? 0 : tracks.Length;
        var lastChanged = rewind ? tracks.Length - 1 : -1;
        var count = rewind ? 0 : objects.Count;
        if (rewind)
        {
            foreach (var obj in objects)
                obj.CurrentUpdater = null;
            Array.Clear(activeBits);
            activeDynamic?.Clear();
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
                batches?[index]?.Reset();
                obj.ResetTransform();
                obj.CurrentUpdater = owner;
                for (var bits = tracks[index].Initial; bits != 0; bits &= bits - 1)
                    obj.CommandMap[(Event)BitOperations.TrailingZeroCount(bits)][0].Execute(obj, currentTime);
                word |= bit;
                count++;
            }
            else
            {
                if ((word & bit) == 0)
                    continue;
                tracks[index].Object.CurrentUpdater = null;
                word &= ~bit;
                count--;
            }
            firstChanged = Math.Min(firstChanged, index);
            lastChanged = Math.Max(lastChanged, index);
        }

        if (activeDynamic != null)
            SelectMixed(currentTime, ref firstChanged, ref lastChanged, ref count);
        if (firstChanged == tracks.Length)
            return;

        // Only enumerate changed words. A late, long-lived particle layer can
        // often be left in place, or shifted as a single overlapping copy.
        var firstWord = firstChanged >> 6;
        var endWord = (lastChanged >> 6) + 1;
        var write = firstWord == 0 ? 0 : LowerBound(firstWord << 6);
        var suffix = endWord == activeBits.Length ? objects.Count : LowerBound(endWord << 6);
        var previous = objects.Count;
        if (count > previous)
            CollectionsMarshal.SetCount(objects, count);
        if (suffix < previous && previous != count)
        {
            var n = previous - suffix;
            Array.Copy(active, suffix, active, count - n, n);
            var items = CollectionsMarshal.AsSpan(objects);
            items.Slice(suffix, n).CopyTo(items.Slice(count - n));
        }
        if (count <= previous)
            CollectionsMarshal.SetCount(objects, count);
        var target = CollectionsMarshal.AsSpan(objects);
        for (var i = firstWord; i < endWord; i++)
        {
            for (var bits = activeBits[i]; bits != 0; bits &= bits - 1)
            {
                var index = i * 64 + BitOperations.TrailingZeroCount(bits);
                active[write] = index;
                target[write++] = tracks[index].Object;
            }
        }

        int LowerBound(int rank)
        {
            var pos = Array.BinarySearch(active, 0, objects.Count, rank);
            return pos < 0 ? ~pos : pos;
        }
    }

    // Trigger commands can extend or shorten their owner's lifetime. Recheck
    // only those live objects and keep the standard start scan and reset order.
    private void SelectMixed(float currentTime, ref int first, ref int last, ref int count)
    {
        for (var i = activeDynamic.Count - 1; i >= 0; i--)
        {
            var rank = activeDynamic[i];
            var obj = tracks[rank].Object;
            if (currentTime >= obj.FrameStartTime && currentTime <= obj.FrameEndTime)
                continue;
            obj.CurrentUpdater = null;
            activeDynamic[i] = activeDynamic[^1];
            activeDynamic.RemoveAt(activeDynamic.Count - 1);
            activeBits[rank >> 6] &= ~(1UL << (rank & 63));
            first = Math.Min(first, rank);
            last = Math.Max(last, rank);
            count--;
        }

        var objects = owner.UpdatingStoryboardObjects;
        var oldCount = objects.Count;
        if (!owner.Scan(currentTime))
            return;
        for (var i = oldCount; i < objects.Count; i++)
        {
            var rank = mixedIndices[objects[i]];
            if (tracks[rank].Dynamic)
                activeDynamic.Add(rank);
            activeBits[rank >> 6] |= 1UL << (rank & 63);
            first = Math.Min(first, rank);
            last = Math.Max(last, rank);
            count++;
        }
        objects.RemoveRange(oldCount, objects.Count - oldCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void UpdateTrack(int index)
    {
        ref readonly var track = ref tracks[active[index]];
        var obj = track.Object;
        if (track.Dynamic)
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
            ApplyMotion(track.Motion, obj);

        obj.UpdateVisibility();
        if (track.Frames != null)
            ((StoryboardAnimation)obj).UpdateFrame(time, track.Frames);
        if (output != null)
            output[index] = new StoryboardSprite(obj);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ApplyMotion(int index, StoryboardObject obj)
    {
        // One motion belongs to one track, even when UpdateActive runs in parallel.
        ref var motion = ref CollectionsMarshal.AsSpan(motions)[index];
        var key = motion.Sample(time, out var progress, out _);
        CollectionsMarshal.AsSpan(keys)[key].Apply(obj, progress);
    }
}
