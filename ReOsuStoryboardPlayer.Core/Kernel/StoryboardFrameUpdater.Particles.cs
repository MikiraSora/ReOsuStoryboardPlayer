using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;

namespace ReOsuStoryboardPlayer.Core.Kernel;

internal sealed partial class StoryboardFrameUpdater
{
    // The endpoints, easing and clock are properties of a particle, not its layer.
    private readonly struct Ramp(in PlaybackChannel key)
    {
        public readonly int Start = key.Start;
        private readonly int end = key.End;
        private readonly float value = key.StartValue, change = key.Change;
        private readonly EasingTypes easing = key.Easing;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Sample(float time) => value + change * ValueCommand.Progress(time, Start, end, easing);
    }

    private readonly struct FadePair(in PlaybackChannel first, in PlaybackChannel last)
    {
        private readonly Ramp enter = new(first), exit = new(last);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte Sample(float time) =>
            (byte)((time >= exit.Start ? exit.Sample(time) : enter.Sample(time)) * 255);
    }

    private bool IsLoopFade(in Track track) =>
        track.Length == 1 && track.Motion < 0 && track.Object.GetType() == typeof(StoryboardObject) &&
        channels[track.First].Sequence is { } sequence && sequence.IsFadeLoop(track.Object);

    // Keep two-key loops in playback order. Gaps between the ramps hold the
    // preceding value. No assumption is made about the direction of the fades.
    private struct LoopFade(StoryboardObject obj, PlaybackSequence loop)
    {
        public readonly StoryboardObject Object = obj;
        private readonly FadePair keys = new(loop.Keys[0], loop.Keys[1]);
        private readonly int start = loop.Start, period = loop.Period;
        private int cycle;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte Sample(float time) => keys.Sample(PlaybackSequence.Wrap(time - start, period, ref cycle));
    }

    private sealed class LoopFadeBatch : Batch
    {
        private readonly LoopFade[] fades;

        public LoopFadeBatch(StoryboardFrameUpdater player, int first, int count) : base(first, count)
        {
            fades = new LoopFade[count];
            for (var i = 0; i < count; i++)
            {
                ref readonly var track = ref player.tracks[first + i];
                fades[i] = new LoopFade(track.Object, player.channels[track.First].Sequence);
            }
        }

        public override int Update(StoryboardFrameUpdater player, int index, int limit)
        {
            while (index < limit && (uint)(player.active[index] - First) < (uint)Count)
            {
                ref var fade = ref fades[player.active[index] - First];
                var obj = fade.Object;
                obj.Color.W = fade.Sample(player.time);
                obj.UpdateVisibility();
                if (player.output != null)
                    player.output[index] = new StoryboardSprite(obj);
                index++;
            }
            return index;
        }
    }

    // A layer can have independent motion clocks, opacity and rotation, with
    // an optional shared blend mode and scale. Keep dissimilar curves separate.
    private readonly record struct MotionLayout(int Fades, int Turn, int Scale, int Blend);

    private bool TryMotionLayout(in Track track, out MotionLayout layout)
    {
        layout = default;
        if (track.Motion < 0 || track.Length < 0 || track.Object.GetType() != typeof(StoryboardObject))
            return false;

        var fades = 0;
        var turn = -1;
        var scale = -1;
        var blend = -1;
        var sequence = channels.AsSpan(track.First, track.Length);
        if (sequence.Length != 0 && sequence[0].Type == Event.Fade)
        {
            fades = sequence[0].HasNext ? 2 : 1;
            if (sequence[fades - 1].Type != Event.Fade)
                return false;
        }
        for (var i = fades; i < sequence.Length; i++)
        {
            ref readonly var ch = ref sequence[i];
            if (ch.HasNext)
                return false;
            if (ch.Type == Event.AdditiveBlend)
                blend = i;
            else if (ch.Sequence is { } rotation && motions[track.Motion].MatchesRotation(rotation))
                turn = i;
            else if (scale < 0 && ch.SameScale(ch))
                scale = i;
            else
                return false;
        }
        layout = new MotionLayout(fades, turn, scale, blend);
        return true;
    }

    private bool MatchesMotion(in Track first, in Track other, MotionLayout layout)
    {
        if (!TryMotionLayout(other, out var next) || layout != next)
            return false;
        if (layout.Blend >= 0 && !channels[first.First + layout.Blend].SameClock(channels[other.First + layout.Blend]))
            return false;
        return layout.Scale < 0 || channels[first.First + layout.Scale].SameScale(channels[other.First + layout.Scale]);
    }

    private readonly struct Particle
    {
        public readonly StoryboardObject Object;
        public readonly FadePair Fades;
        public readonly Ramp Rotation;

        public Particle(StoryboardObject obj, ReadOnlySpan<PlaybackChannel> sequence, MotionLayout layout)
        {
            Object = obj;
            if (layout.Fades != 0)
                Fades = new FadePair(sequence[0], sequence[layout.Fades - 1]);
            if (layout.Turn >= 0)
                Rotation = new Ramp(sequence[layout.Turn].Sequence.Keys[0]);
        }
    }

    private sealed class MotionBatch : Batch
    {
        private readonly Particle[] particles;
        private readonly MotionLayout layout;
        private readonly int firstMotion;

        public MotionBatch(StoryboardFrameUpdater player, int first, int count, MotionLayout layout) : base(first, count)
        {
            this.layout = layout;
            firstMotion = player.tracks[first].Motion;
            particles = new Particle[count];
            for (var i = 0; i < count; i++)
            {
                ref readonly var track = ref player.tracks[first + i];
                particles[i] = new Particle(track.Object, player.channels.AsSpan(track.First, track.Length), layout);
            }
        }

        public override int Update(StoryboardFrameUpdater player, int index, int limit)
        {
            var t = player.time;
            var first = particles[player.active[index] - First].Object;
            var template = player.tracks[First].First;
            if (layout.Scale >= 0)
                player.channels[template + layout.Scale].Apply(first, t);
            if (layout.Blend >= 0)
                player.channels[template + layout.Blend].Apply(first, t);
            // All ranks in this run have one motion each, prepared in Z order.
            var clocks = CollectionsMarshal.AsSpan(player.motions).Slice(firstMotion, Count);
            var keys = CollectionsMarshal.AsSpan(player.keys);
            while (index < limit && (uint)(player.active[index] - First) < (uint)Count)
            {
                var i = player.active[index] - First;
                ref readonly var p = ref particles[i];
                var obj = p.Object;
                var wrapped = clocks[i].Apply(obj, t, keys);
                if (layout.Fades != 0)
                    obj.Color.W = p.Fades.Sample(t);
                if (layout.Turn >= 0)
                    obj.Rotate = p.Rotation.Sample(wrapped);
                if (layout.Scale >= 0)
                    obj.Scale = first.Scale;
                if (layout.Blend >= 0)
                    obj.IsAdditive = first.IsAdditive;
                obj.UpdateVisibility();
                if (player.output != null)
                    player.output[index] = new StoryboardSprite(obj);
                index++;
            }
            return index;
        }
    }
}
