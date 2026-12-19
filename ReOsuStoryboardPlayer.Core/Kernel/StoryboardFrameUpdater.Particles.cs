using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;

namespace ReOsuStoryboardPlayer.Core.Kernel;

internal sealed partial class StoryboardFrameUpdater
{
    private static bool IsLoopFade(in Track track)
    {
        if (track.Length != 1 || track.Motion >= 0 || track.Object.GetType() != typeof(StoryboardObject) ||
            !track.Object.CommandMap.TryGetValue(Event.Fade, out var fade) || fade.Count != 1 ||
            fade[0] is not LoopSubTimelineCommand loop || loop.Timeline.Overlay || loop.Timeline.Count != 2 ||
            track.Object.FrameStartTime < loop.StartTime || track.Object.FrameEndTime > loop.EndTime ||
            (float)loop.EndTime - loop.StartTime > 1 << 24)
            return false;
        var keys = loop.Timeline;
        return keys[0].GetType() == typeof(FadeCommand) && keys[1].GetType() == typeof(FadeCommand) &&
               keys[0].StartTime == 0 && keys[0].EndTime > 0 && keys[1].StartTime == keys[0].EndTime &&
               keys[1].EndTime > keys[1].StartTime && keys[1].EndTime == loop.Period &&
               ((FadeCommand)keys[0]).Easing == EasingTypes.None && ((FadeCommand)keys[1]).Easing == EasingTypes.None;
    }

    // Keep the two ramps together. Each particle can have a different period,
    // split point and amplitude, even when the whole layer starts at once.
    private struct LoopFade
    {
        public readonly StoryboardObject Object;
        private readonly int start, period, split;
        private readonly float a, da, b, db;
        private int cycle;

        public LoopFade(StoryboardObject obj)
        {
            Object = obj;
            var loop = (LoopSubTimelineCommand)obj.CommandMap[Event.Fade][0];
            var first = (FadeCommand)loop.Timeline[0];
            var second = (FadeCommand)loop.Timeline[1];
            start = loop.StartTime;
            period = loop.Period;
            split = second.StartTime;
            a = first.StartValue;
            da = first.EndValue - a;
            b = second.StartValue;
            db = second.EndValue - b;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte Sample(float time)
        {
            var elapsed = time - start;
            var local = elapsed - cycle;
            // Within the exact integer range a cached cycle offset is equivalent
            // to remainder. Recompute it on a wrap or a seek in either direction.
            if (local < 0 || local >= period)
            {
                local = elapsed % period;
                cycle = (int)(elapsed - local);
            }
            var value = local < split
                ? a + da * (local / split)
                : b + db * ((local - split) / (period - split));
            return (byte)(value * 255);
        }
    }

    private sealed class LoopFadeBatch : Batch
    {
        private readonly LoopFade[] fades;

        public LoopFadeBatch(StoryboardFrameUpdater player, int first, int count) : base(first, count)
        {
            fades = new LoopFade[count];
            for (var i = 0; i < count; i++)
                fades[i] = new LoopFade(player.tracks[first + i].Object);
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

    // A moving layer can have independent fade times and rotation phases, but
    // one scale timeline and blend mode. Compare the latter on load, including
    // the keys of nested loops. Other channels stay on the normal evaluator.
    private bool IsMotionParticle(in Track track, int first = -1)
    {
        if (track.Motion < 0 || track.Length < 2 || track.Object.GetType() != typeof(StoryboardObject) ||
            (first >= 0 && track.Length != tracks[first].Length))
            return false;
        var offset = track.First;
        ref readonly var a = ref channels[offset];
        ref readonly var b = ref channels[offset + 1];
        if (!a.HasNext || a.Type != Event.Fade || b.Type != Event.Fade || !a.Linear || !b.Linear)
            return false;

        var template = first < 0 ? offset : tracks[first].First;
        for (var i = 2; i < track.Length; i++)
        {
            ref readonly var ch = ref channels[offset + i];
            ref readonly var original = ref channels[template + i];
            if (ch.HasNext)
                return false;
            if (ch.Type == Event.AdditiveBlend && ch.SameClock(original))
                continue;
            if (ch.Sequence is { } rotation && motions[track.Motion].TryRotation(rotation, out _) &&
                (first < 0 || (original.Sequence is { } other && motions[tracks[first].Motion].TryRotation(other, out _))))
                continue;
            if (!ch.SameScale(original))
                return false;
        }
        return true;
    }

    private readonly struct Ramp(in PlaybackChannel key)
    {
        public readonly int Start = key.Start;
        private readonly int end = key.End;
        private readonly float value = key.StartValue, change = key.Change;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Sample(float t) => value + change * ValueCommand.Progress(t, Start, end, EasingTypes.None);
    }

    private readonly struct Particle(StoryboardObject obj, in PlaybackChannel fadeIn, in PlaybackChannel fadeOut,
        in PlaybackChannel rotation)
    {
        public readonly StoryboardObject Object = obj;
        private readonly Ramp enter = new(fadeIn), exit = new(fadeOut);
        private readonly float angle = rotation.StartValue, turn = rotation.Change;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte Alpha(float time) => (byte)((time >= exit.Start ? exit.Sample(time) : enter.Sample(time)) * 255);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Rotate(float t) => angle + turn * t;
    }

    private sealed class MotionBatch : Batch
    {
        private readonly Particle[] particles;
        private readonly int firstMotion;
        private readonly int scale, blend;
        private readonly bool rotate;

        public MotionBatch(StoryboardFrameUpdater player, int first, int count) : base(first, count)
        {
            ref readonly var template = ref player.tracks[first];
            firstMotion = template.Motion;
            var rotation = 0;
            for (var j = 2; j < template.Length; j++)
            {
                ref readonly var ch = ref player.channels[template.First + j];
                if (ch.Type == Event.AdditiveBlend)
                    blend = template.First + j;
                else if (ch.Sequence is { } seq && player.motions[firstMotion].TryRotation(seq, out _))
                    rotation = j;
                else
                    scale = template.First + j;
            }
            rotate = rotation != 0;
            particles = new Particle[count];
            for (var i = 0; i < count; i++)
            {
                ref readonly var track = ref player.tracks[first + i];
                PlaybackChannel turn = default;
                if (rotate)
                    player.motions[track.Motion].TryRotation(player.channels[track.First + rotation].Sequence, out turn);
                particles[i] = new Particle(track.Object, player.channels[track.First], player.channels[track.First + 1], turn);
            }
        }

        public override int Update(StoryboardFrameUpdater player, int index, int limit)
        {
            var t = player.time;
            var first = particles[player.active[index] - First].Object;
            if (scale != 0)
                player.channels[scale].Apply(first, t);
            if (blend != 0)
                player.channels[blend].Apply(first, t);
            var clocks = CollectionsMarshal.AsSpan(player.motions);
            var keys = CollectionsMarshal.AsSpan(player.keys);
            while (index < limit && (uint)(player.active[index] - First) < (uint)Count)
            {
                var i = player.active[index] - First;
                ref readonly var p = ref particles[i];
                var obj = p.Object;
                ref var clock = ref clocks[firstMotion + i];
                var key = clock.Sample(t, out var progress, out var wrapped);
                keys[key].Apply(obj, progress);
                obj.Color.W = p.Alpha(t);
                if (rotate)
                    obj.Rotate = p.Rotate(wrapped / clock.Period);
                if (scale != 0)
                    obj.Scale = first.Scale;
                if (blend != 0)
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
