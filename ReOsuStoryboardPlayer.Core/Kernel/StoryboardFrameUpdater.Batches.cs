using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using ByteVec4 = ReOsuStoryboardPlayer.Core.PrimitiveValue.ByteVec4;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;

namespace ReOsuStoryboardPlayer.Core.Kernel;

internal sealed partial class StoryboardFrameUpdater
{
    private readonly Batch[] batches;

    private Batch[] BuildBatches()
    {
        Batch[] result = null;
#if !DEBUG
        // In debug builds keep recording the individual executed commands.
        const int minimum = 32;
        for (var first = 0; first <= tracks.Length - minimum;)
        {
            ref readonly var track = ref tracks[first];
            var loopFade = IsLoopFade(track);
            var layout = default(MotionLayout);
            if (loopFade || TryMotionLayout(track, out layout))
            {
                var end = first + 1;
                while (end < tracks.Length && (loopFade ? IsLoopFade(tracks[end]) : MatchesMotion(track, tracks[end], layout)))
                    end++;
                if (end - first >= minimum)
                {
                    result ??= new Batch[tracks.Length];
                    Batch batch = loopFade
                        ? new LoopFadeBatch(this, first, end - first)
                        : new MotionBatch(this, first, end - first, layout);
                    // Different lifetimes can leave any rank at the head of a run.
                    Array.Fill(result, batch, first, end - first);
                }
                first = end;
                continue;
            }

            // Equal lifetimes and consecutive Z ranks guarantee that a shared
            // batch is entirely absent or contiguous, including on seeks.
            if (mixedIndices != null || track.Object.GetType() != typeof(StoryboardObject) || track.Length <= 0 ||
                channels[track.First].Type != Event.Fade)
            {
                first++;
                continue;
            }

            var fadeCount = channels[track.First].HasNext ? 2 : 1;
            var steps = track.Length == 1 && track.Motion < 0 && channels[track.First].Instant;
            var color = track.Length == fadeCount + 1 && channels[track.First + fadeCount].Type == Event.Color &&
                        !channels[track.First + fadeCount].HasNext;
            if (!color && track.Length != fadeCount)
            {
                first++;
                continue;
            }

            var next = first + 1;
            for (; next < tracks.Length; next++)
            {
                ref readonly var other = ref tracks[next];
                if (other.Object.GetType() != typeof(StoryboardObject) ||
                    other.Object.FrameStartTime != track.Object.FrameStartTime ||
                    other.Object.FrameEndTime != track.Object.FrameEndTime ||
                    other.Length != track.Length || (other.Motion < 0) != (track.Motion < 0))
                    break;

                ref readonly var fade = ref channels[other.First];
                if (steps)
                {
                    if (fade.Type != Event.Fade || !fade.Instant)
                        break;
                }
                else if (!channels[track.First].SameFade(fade) ||
                         (fadeCount == 2 && !channels[track.First + 1].SameFade(channels[other.First + 1])) ||
                         (color && !channels[track.First + fadeCount].SameClock(channels[other.First + fadeCount])))
                    break;
            }

            var count = next - first;
            if (count >= minimum)
            {
                result ??= new Batch[tracks.Length];
                result[first] = steps
                    ? new StepBatch(this, first, count)
                    : new SharedBatch(this, first, count, color ? fadeCount : 0);
            }
            first = next;
        }

        for (var first = 0; first <= tracks.Length - minimum;)
        {
            // Skip whole specialized batches. Equal-lifetime batches only
            // store their entry point at the first rank.
            if (result?[first] is { } existing)
            {
                first += existing.Count;
                continue;
            }
            if (!tracks[first].ChannelsOnly)
            {
                first++;
                continue;
            }
            var end = first + 1;
            while (end < tracks.Length && result?[end] == null && tracks[end].ChannelsOnly)
                end++;
            if (end - first >= minimum)
            {
                result ??= new Batch[tracks.Length];
                Array.Fill(result, new DirectBatch(first, end - first), first, end - first);
            }
            first = end;
        }
#endif
        return result;
    }

    private abstract class Batch(int first, int count)
    {
        protected readonly int First = first;
        public readonly int Count = count;
        public virtual void Reset() { }
        public abstract int Update(StoryboardFrameUpdater player, int index, int limit);
    }

    // With only instantaneous alpha changes, even invisible objects must remain
    // in the public frame. Patch the snapshot in time order and copy it in Z order.
    private sealed class StepBatch : Batch
    {
        private readonly (int Time, int Index)[] changes;
        private readonly StoryboardSprite[] sprites;
        private int cursor;

        public StepBatch(StoryboardFrameUpdater player, int first, int count) : base(first, count)
        {
            sprites = new StoryboardSprite[count];
            changes = new (int, int)[count];
            for (var i = 0; i < count; i++)
                changes[i] = (player.channels[player.tracks[first + i].First].Start, i);
            Array.Sort(changes);
        }

        public override void Reset() => cursor = -1;

        public override int Update(StoryboardFrameUpdater player, int index, int limit)
        {
            if (cursor < 0)
            {
                for (var i = 0; i < Count; i++)
                    Refresh(player, i);
                cursor = 0;
                while (cursor < Count && changes[cursor].Time < player.time)
                    cursor++;
            }
            else
            {
                // ValueCommand holds the start value at the exact instant.
                while (cursor < Count && changes[cursor].Time < player.time)
                    Refresh(player, changes[cursor++].Index);
            }
            if (player.output != null)
                sprites.AsSpan().CopyTo(player.output.AsSpan(index, Count));
            return index + Count;
        }

        private void Refresh(StoryboardFrameUpdater player, int i)
        {
            ref readonly var track = ref player.tracks[First + i];
            player.channels[track.First].Apply(track.Object, player.time);
            track.Object.UpdateVisibility();
            sprites[i] = new StoryboardSprite(track.Object);
        }
    }

    private sealed class SharedBatch : Batch
    {
        private readonly int colorOffset;
        private readonly float[] colors;
        private readonly int[] packed;

        public SharedBatch(StoryboardFrameUpdater player, int first, int count, int colorOffset) : base(first, count)
        {
            this.colorOffset = colorOffset;
            if (colorOffset == 0 || !Vector.IsHardwareAccelerated)
                return;

            // Six planar arrays in a single allocation. Each lane is one sprite.
            colors = new float[count * 6];
            packed = new int[count];
            for (var i = 0; i < count; i++)
            {
                ref readonly var c = ref player.channels[player.tracks[first + i].First + colorOffset];
                var a = c.StartColor;
                var b = c.EndColor;
                colors[i] = a.X;
                colors[i + count] = a.Y;
                colors[i + 2 * count] = a.Z;
                colors[i + 3 * count] = b.X - a.X;
                colors[i + 4 * count] = b.Y - a.Y;
                colors[i + 5 * count] = b.Z - a.Z;
            }
        }

        public override int Update(StoryboardFrameUpdater player, int index, int limit)
        {
            ref readonly var first = ref player.tracks[First];
            var fade = first.First;
            if (player.channels[fade].HasNext && player.channels[fade + 1].Started(player.time))
                fade++;
            player.channels[fade].Apply(first.Object, player.time);
            var alpha = first.Object.Color.W;
            var progress = colorOffset == 0 ? 0 : player.channels[first.First + colorOffset].Progress(player.time);
            // Interpolation stays in byte range only for non-overshooting easing.
            var lanes = colors != null && progress is >= 0 and <= 1 && BitConverter.IsLittleEndian
                ? Interpolate(progress, alpha) : 0;
            var objects = CollectionsMarshal.AsSpan(player.owner.UpdatingStoryboardObjects).Slice(index, Count);
            var motions = CollectionsMarshal.AsSpan(player.motions);
            var keys = CollectionsMarshal.AsSpan(player.keys);
            for (var i = 0; i < objects.Length; i++)
            {
                var obj = objects[i];
                // SIMD packs R, G, B and the common alpha in ByteVec4 field order.
                if (i < lanes)
                    obj.Color = Unsafe.BitCast<int, ByteVec4>(packed[i]);
                else
                {
                    if (colorOffset != 0)
                    {
                        ref readonly var c = ref player.channels[player.tracks[First + i].First + colorOffset];
                        obj.Color = ColorCommand.Interpolate(c.StartColor, c.EndColor, progress);
                    }
                    obj.Color.W = alpha;
                }
                if (first.Motion >= 0)
                    motions[first.Motion + i].Apply(obj, player.time, keys);
                obj.UpdateVisibility();
                if (player.output != null)
                    player.output[index + i] = new StoryboardSprite(obj);
            }
            return index + Count;
        }

        private int Interpolate(float progress, byte alpha)
        {
            var t = new Vector<float>(progress);
            var a = new Vector<int>(alpha << 24);
            var i = 0;
            for (; i <= Count - Vector<float>.Count; i += Vector<float>.Count)
            {
                var r = Channel(i);
                var g = Channel(Count + i);
                var b = Channel(2 * Count + i);
                (r | (g << 8) | (b << 16) | a).CopyTo(packed, i);
            }
            return i;

            Vector<int> Channel(int offset) => Vector.ConvertToInt32(
                new Vector<float>(colors, offset) + new Vector<float>(colors, offset + 3 * Count) * t);
        }
    }

    // The remaining runs only need their own channels. Resolve the
    // animation, motion and trigger checks once when building the run.
    private sealed class DirectBatch(int first, int count) : Batch(first, count)
    {
        public override int Update(StoryboardFrameUpdater player, int index, int limit)
        {
            var now = player.time;
            var entries = player.channels;
            while (index < limit && (uint)(player.active[index] - First) < (uint)Count)
            {
                ref readonly var track = ref player.tracks[player.active[index]];
                var obj = track.Object;
                ApplyChannels(obj, entries.AsSpan(track.First, track.Length), now);
                obj.UpdateVisibility();
                if (player.output != null)
                    player.output[index] = new StoryboardSprite(obj);
                index++;
            }
            return index;
        }
    }
}
