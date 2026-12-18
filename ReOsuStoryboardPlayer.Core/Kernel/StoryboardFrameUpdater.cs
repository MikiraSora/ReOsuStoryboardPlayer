using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.Commands.Group;

namespace ReOsuStoryboardPlayer.Core.Kernel;

/// <summary>Playback index for storyboards whose command timelines are fixed after loading.</summary>
internal sealed class StoryboardFrameUpdater
{
    private readonly struct Track(StoryboardObject obj, int first, int length, string[] frames, int motion)
    {
        public readonly StoryboardObject Object = obj;
        public readonly int Start = obj.FrameStartTime;
        public readonly int End = obj.FrameEndTime;
        public readonly int First = first;
        public readonly int Length = length;
        public readonly string[] Frames = frames;
        public readonly int Motion = motion;
    }

    private readonly struct Channel(CommandTimeline timeline)
    {
        private readonly Command single = timeline.Count == 1 ? timeline[0] : null;

        public Command Pick(float currentTime) => single ?? timeline.PickCommand(currentTime);
    }

    private readonly record struct Motion(int Start, int End, int Period, int Step, int Offset);
    private readonly record struct Key(MoveXCommand X, MoveYCommand Y);
    private readonly List<Motion> motions = new();
    private readonly List<Key> keys = new();

    private readonly StoryboardUpdater owner;
    private readonly Track[] tracks;
    private readonly int[] active;
    private readonly Channel[] channels;
    private readonly ParallelOptions parallelOptions = new();
    private readonly Action<int> updateTrack;
    private float time = float.NegativeInfinity;
    private float nextStart = float.NegativeInfinity;
    private float firstEnd = float.PositiveInfinity;

    internal StoryboardFrameUpdater(StoryboardUpdater owner)
    {
        this.owner = owner;
        var ordered = owner.StoryboardObjectList.ToArray();
        Array.Sort(ordered, static (a, b) => a.Z.CompareTo(b.Z));
        tracks = new Track[ordered.Length];
        active = new int[ordered.Length];
        updateTrack = UpdateTrack;
        var frameCache = new Dictionary<(string, string, int), string[]>();
        var entries = new List<Channel>();
        for (var i = 0; i < ordered.Length; i++)
        {
            var obj = ordered[i];
            var first = entries.Count;
            var motion = PrepareMotion(obj);
            // Flatten the SortedDictionary once, preserving event order. Single-command
            // tracks need no search. Core already dispatches loops via their sub-timelines.
            foreach (var (type, timeline) in obj.CommandMap)
            {
                if (type == Event.Loop || timeline.Count == 0 ||
                    (motion >= 0 && type is Event.MoveX or Event.MoveY))
                    continue;
                entries.Add(new Channel(timeline));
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
            tracks[i] = new Track(obj, first, entries.Count - first, frames, motion);
        }
        channels = entries.ToArray();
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
                x.StartTime != i * step || x.EndTime != (i + 1) * step ||
                y.StartTime != x.StartTime || y.EndTime != x.EndTime)
                return -1;
        }

        motions.Add(new Motion(mx[0].StartTime, mx[0].EndTime, loop.CostTime, step, keys.Count));
        for (var i = 0; i < xs.Count; i++)
            keys.Add(new Key((MoveXCommand)xs[i], (MoveYCommand)ys[i]));
        return motions.Count - 1;
    }

    internal void Update(float currentTime)
    {
        // Lifetimes include both endpoints. Rebuild in Z order only across a boundary or seek.
        if (currentTime < time || currentTime >= nextStart || currentTime > firstEnd)
            SelectActive(currentTime);
        time = currentTime;
        var count = owner.UpdatingStoryboardObjects.Count;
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
        foreach (var obj in objects)
        {
            if (currentTime < time || currentTime > obj.FrameEndTime)
                obj.CurrentUpdater = null;
        }
        objects.Clear();
        nextStart = firstEnd = float.PositiveInfinity;
        for (var i = 0; i < tracks.Length; i++)
        {
            ref readonly var track = ref tracks[i];
            if (currentTime < track.Start)
                nextStart = Math.Min(nextStart, track.Start);
            else if (currentTime <= track.End)
            {
                if (currentTime < time || time < track.Start)
                {
                    track.Object.ResetTransform();
                    track.Object.CurrentUpdater = owner;
                }
                firstEnd = Math.Min(firstEnd, track.End);
                active[objects.Count] = i;
                objects.Add(track.Object);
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
            return;
        }

#if DEBUG
        obj.ClearExecutedCommands();
#endif
        foreach (var channel in channels.AsSpan(track.First, track.Length))
        {
            var command = channel.Pick(time);
            if (command != null)
                obj.ExecuteCommand(command, time);
        }

        if (track.Motion >= 0)
        {
            var motion = motions[track.Motion];
            // At the exact loop endpoint Core wraps to zero. Later frames hold the final position.
            var local = time < motion.Start ? 0 : time > motion.End ? motion.Period : (time - motion.Start) % motion.Period;
            var key = keys[motion.Offset + Math.Min((int)local, motion.Period - 1) / motion.Step];
            obj.ExecuteCommand(key.X, local);
            obj.ExecuteCommand(key.Y, local);
        }

        obj.UpdateVisibility();
        if (track.Frames != null)
            ((StoryboardAnimation)obj).UpdateFrame(time, track.Frames);
    }
}
