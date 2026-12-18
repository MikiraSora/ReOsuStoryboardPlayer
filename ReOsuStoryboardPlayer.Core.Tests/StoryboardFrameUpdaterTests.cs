using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.Commands.Group;
using ReOsuStoryboardPlayer.Core.Commands.Group.Trigger;
using ReOsuStoryboardPlayer.Core.Commands.Group.Trigger.TriggerCondition;
using ReOsuStoryboardPlayer.Core.Kernel;
using ReOsuStoryboardPlayer.Core.Optimzer.DefaultOptimzer;
using ReOsuStoryboardPlayer.Core.Parser;
using ReOsuStoryboardPlayer.Core.Parser.Stream;
using ReOsuStoryboardPlayer.Core.Utils;
using Xunit;

namespace ReOsuStoryboardPlayer.Core.Tests;

public class StoryboardFrameUpdaterTests
{
    [Fact]
    public void ReadsEventsAndCombinesLayersInSourceOrder()
    {
        const string text = """
            [Events]
            Sprite,Foreground,Centre,"front.png",320,240
             F,0,0,1000,0,1
            Sprite,Background,Centre,"back.png",320,240
             F,0,0,1000,0,1
            """;
        using var reader = new OsuFileReader(new MemoryStream(Encoding.UTF8.GetBytes(text)));
        var osu = StoryboardParser.Read(reader);
        var later = new StoryboardObject { FileLine = 30, layer = Layer.Background };
        var earlier = new StoryboardObject { FileLine = 10, layer = Layer.Background };
        var result = StoryboardParser.CombineLayers(osu, [later, earlier]);

        Assert.Equal(4, result.Count);
        Assert.Equal("back.png", result[0].ImageFilePath);
        Assert.Same(earlier, result[1]);
        Assert.Same(later, result[2]);
        Assert.Equal("front.png", result[3].ImageFilePath);
        for (var i = 0; i < result.Count; i++)
        {
            Assert.Equal(i, result[i].Z);
            Assert.Equal(i is 1 or 2, result[i].FromOsbFile);
        }
    }

    [Fact]
    public void TriggersCanAttachCommandsAfterPlaybackStarts()
    {
        var obj = new StoryboardObject { FrameStartTime = 0, FrameEndTime = 1000 };
        var trigger = new TriggerCommand
        {
            StartTime = 0, EndTime = 1000, Condition = new GameStateTriggerCondition()
        };
        trigger.AddSubCommand(new FadeCommand { StartTime = 0, EndTime = 100, EndValue = 1 });
        trigger.UpdateSubCommand();
        obj.AddCommand(trigger);
        try
        {
            var updater = StoryboardUpdater.CreateForPlayback([obj]);
            updater.Update(0);
            Assert.False(obj.IsVisible);
            trigger.Trig(200);
            updater.Update(250);
            Assert.True(obj.IsVisible);
            Assert.Equal(127, obj.Color.W);
            updater.Update(0);
            Assert.False(trigger.Trigged);
            Assert.False(obj.IsVisible);
        }
        finally
        {
            TriggerListener.DefaultListener.Remove(obj);
        }
    }

    [Fact]
    public void InitialEffectsLeaveTriggerControlledChannelsIntact()
    {
        var sprite = new StoryboardObject();
        sprite.AddCommand(new ScaleCommand { StartTime = 50, EndTime = 50, StartValue = 2, EndValue = 2 });
        sprite.AddCommand(new FadeCommand { StartTime = 50, EndTime = 50, EndValue = 1 });
        var trigger = new TriggerCommand
        {
            StartTime = 50, EndTime = 1000, Condition = new GameStateTriggerCondition()
        };
        trigger.AddSubCommand(new FadeCommand { EndTime = 100, EndValue = 1 });
        trigger.UpdateSubCommand();
        sprite.AddCommand(trigger);
        try
        {
            sprite.CalculateAndApplyBaseFrameTime();
            Assert.Equal(50, sprite.FrameStartTime);
            Assert.Equal(1000, sprite.FrameEndTime);
            var count = 0;
            new RuntimeOptimzer().TrimInitalEffect([sprite], ref count);
            Assert.True(sprite.CommandMap.ContainsKey(Event.Fade));
            Assert.False(sprite.CommandMap.ContainsKey(Event.Scale));
            sprite.ResetTransform();
            Assert.Equal(2f, sprite.Scale.X);
        }
        finally
        {
            TriggerListener.DefaultListener.Remove(sprite);
        }
    }

    [Theory]
    [InlineData(LoopType.LoopForever, 100)]
    [InlineData(LoopType.LoopOnce, 75)]
    public void MatchesCoreAcrossSeeksAndLoopBoundaries(LoopType animationLoop, int split)
    {
        List<StoryboardObject> CreateObjects()
        {
            var sprite = new StoryboardObject { Z = 2, ImageFilePath = "sprite", FrameStartTime = 0, FrameEndTime = 900 };
            var loop = new LoopCommand { StartTime = 100, LoopCount = 3 };
            loop.AddSubCommand(new MoveXCommand { EndTime = split, EndValue = 500, Easing = EasingTypes.Out });
            loop.AddSubCommand(new MoveYCommand { EndTime = split, EndValue = 120, Easing = EasingTypes.In });
            loop.AddSubCommand(new MoveXCommand { StartTime = split, EndTime = 200, StartValue = 500, EndValue = 80 });
            loop.AddSubCommand(new MoveYCommand { StartTime = split, EndTime = 200, StartValue = 120, EndValue = 20 });
            loop.UpdateSubCommand();
            sprite.AddCommand(loop);
            sprite.AddCommand(new FadeCommand { StartTime = 50, EndTime = 150, EndValue = 1 });
            sprite.AddCommand(new FadeCommand { StartTime = 600, EndTime = 800, StartValue = 1 });
            sprite.AddCommand(new AdditiveBlendCommand { StartTime = 130, EndTime = 300 });

            var animation = new StoryboardAnimation
            {
                Z = 1, FrameStartTime = 50, FrameEndTime = 300, FrameDelay = 75, FrameCount = 3,
                FrameBaseImagePath = "frame", FrameFileExtension = ".png", LoopType = animationLoop
            };
            return [sprite, animation, new StoryboardObject { Z = 0, FrameStartTime = 300, FrameEndTime = 300 }];
        }

        var reference = new StoryboardUpdater(CreateObjects());
        var actual = StoryboardUpdater.CreateForPlayback(CreateObjects());
        float[] times = [-1, 0, 50, 99.9f, 100, 125, 175, 199.99f, 200, 275, 299.999f, 300, 300.1f,
            601, 699.99f, 700, 700.1f, 900, 901, 130, 300, 50, 900, -1];
        foreach (var time in times)
        {
            reference.Update(time);
            actual.Update(time);
            var expected = reference.UpdatingStoryboardObjects;
            var result = actual.UpdatingStoryboardObjects;
            Assert.Equal(expected.Count, result.Count);
            for (var i = 0; i < expected.Count; i++)
            {
                var a = expected[i];
                var b = result[i];
                Assert.Same(actual, b.CurrentUpdater);
                Assert.Equal(a.IsVisible, b.IsVisible);
                Assert.Equal((a.Z, a.ImageFilePath, a.Postion.X, a.Postion.Y, a.Color.W, a.IsAdditive),
                    (b.Z, b.ImageFilePath, b.Postion.X, b.Postion.Y, b.Color.W, b.IsAdditive));
            }
        }
    }

    [Fact]
    public void BoundaryIndexMatchesInclusiveLifetimesAcrossWordsAndSeeks()
    {
        var objects = Enumerable.Range(0, 195).Select(i => new StoryboardObject
        {
            Z = 194 - i, FrameStartTime = i % 13 - 6, FrameEndTime = i % 13 - 6 + i % 5
        }).ToList();
        var updater = StoryboardUpdater.CreateForPlayback(objects);
        var max = 0;
        foreach (var time in Enumerable.Range(-7, 20).Select(i => (float)i)
                     .Concat([1.5f, 1.5f, 6, 6.01f, -100, 100, 0, -6, -5, 1, 7]))
        {
            updater.Update(time);
            var expected = objects.Where(obj => obj.FrameStartTime <= time && time <= obj.FrameEndTime)
                .OrderBy(obj => obj.Z).Select(obj => obj.Z).ToArray();
            max = Math.Max(max, expected.Length);
            Assert.Equal(expected, updater.UpdatingStoryboardObjects.Select(obj => obj.Z));
            foreach (var obj in objects)
                Assert.Same(obj.FrameStartTime <= time && time <= obj.FrameEndTime ? updater : null, obj.CurrentUpdater);
        }
        Assert.Equal(max, objects.CalculateMaxUpdatingObjectsCount());
    }

    [Fact]
    public void BoundaryChangesDoNotAllocate()
    {
        var objects = Enumerable.Range(0, 300).Select(i => new StoryboardObject
        {
            Z = i, FrameStartTime = i, FrameEndTime = i + 10
        }).ToList();
        var updater = StoryboardUpdater.CreateForPlayback(objects);
        updater.Update(0);
        updater.Update(12);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 13; i <= 310; i++)
            updater.Update(i);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void ActiveObjectsAreReleasedOnExpiryAndRewind()
    {
        var obj = new StoryboardObject { FrameStartTime = 50, FrameEndTime = 75 };
        var updater = StoryboardUpdater.CreateForPlayback([obj]);
        updater.Update(75);
        Assert.Same(updater, obj.CurrentUpdater);
        updater.Update(76);
        Assert.Null(obj.CurrentUpdater);
        updater.Update(50);
        Assert.Same(updater, obj.CurrentUpdater);
        updater.Update(49);
        Assert.Null(obj.CurrentUpdater);
    }

    [Fact]
    public void SteadyStateDoesNotAllocateForEachSpriteOrAnimationFrame()
    {
        var sprite = new StoryboardAnimation
        {
            FrameStartTime = 0, FrameEndTime = 10000, FrameDelay = 10, FrameCount = 4,
            FrameBaseImagePath = "frame", FrameFileExtension = ".png", LoopType = LoopType.LoopForever
        };
        sprite.AddCommand(new ScaleCommand { EndTime = 10000, EndValue = 2 });
        var updater = StoryboardUpdater.CreateForPlayback([sprite]);
        updater.Update(0);
        updater.Update(10);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var t = 20; t < 10000; t += 10)
            updater.Update(t);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
