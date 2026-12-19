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
using ReOsuStoryboardPlayer.Core.PrimitiveValue;
using ReOsuStoryboardPlayer.Core.Utils;
using Xunit;

namespace ReOsuStoryboardPlayer.Core.Tests;

[Collection("Storyboard playback")]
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
    public void BackgroundOffsetsCanBeOmitted()
    {
        const string text = "[Events]\n0,0,\"image.jpg\"\n";
        using var reader = new OsuFileReader(new MemoryStream(Encoding.UTF8.GetBytes(text)));
        var background = Assert.IsType<StoryboardBackgroundObject>(Assert.Single(StoryboardParser.Read(reader)));
        background.ResetTransform();
        Assert.Equal(new Vector(320, 240), background.Postion);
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
            var sprite = new StoryboardObject { Z = 2, FrameStartTime = 20, FrameEndTime = 500 };
            sprite.AddCommand(new MoveXCommand { EndTime = 500, EndValue = 100 });
            var updater = StoryboardUpdater.CreateForPlayback([obj, sprite]);
            updater.Update(0);
            Assert.False(obj.IsVisible);
            trigger.Trig(200);
            updater.Update(250);
            Assert.True(obj.IsVisible);
            Assert.Equal(127, obj.Color.W);
            Assert.Equal(50, sprite.Postion.X);
            updater.Update(501);
            Assert.Single(updater.UpdatingStoryboardObjects);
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
    public void RetriggeringReusesAnExistingChannelWithoutFreezingItsCommands()
    {
        var obj = new StoryboardObject { FrameStartTime = 0, FrameEndTime = 1000 };
        obj.AddCommand(new FadeCommand { EndTime = 1000, StartValue = .25f, EndValue = .25f });
        var trigger = new TriggerCommand { EndTime = 1000, Condition = new GameStateTriggerCondition() };
        trigger.AddSubCommand(new FadeCommand { EndTime = 100, EndValue = 1 });
        trigger.UpdateSubCommand();
        obj.AddCommand(trigger);
        try
        {
            var player = StoryboardUpdater.CreateForPlayback([obj]);
            var frame = new StoryboardFrame();
            var channels = obj.CommandMap.Count;
            void Check(float time, byte alpha)
            {
                player.Update(time, frame);
                Assert.Equal(channels, obj.CommandMap.Count);
                Assert.Equal(alpha, obj.Color.W);
                Assert.Equal(alpha, frame.Sprites[0].Color.W);
            }

            Check(0, 63);
            trigger.Trig(200);
            Check(250, 127);
            trigger.Trig(260);
            Check(285, 63);
            Check(335, 191);
            Check(365, 63);
            Check(0, 63);
        }
        finally
        {
            TriggerListener.DefaultListener.Remove(obj);
        }
    }

    [Fact]
    public void MixedPlaybackExtendsATriggerAcrossFixedExpirationsAndRewinds()
    {
        var sprite = new StoryboardObject { Z = 80, FrameStartTime = 10, FrameEndTime = 100 };
        var trigger = new TriggerCommand { StartTime = 10, EndTime = 100, Condition = new GameStateTriggerCondition() };
        trigger.AddSubCommand(new FadeCommand { EndTime = 75, EndValue = 1 });
        trigger.UpdateSubCommand();
        sprite.AddCommand(trigger);
        try
        {
            var objects = Enumerable.Range(0, 195).Where(i => i != sprite.Z)
                .Select(i => new StoryboardObject { Z = i, FrameStartTime = i % 45, FrameEndTime = 61 + i % 106 })
                .Append(sprite).ToList();
            var player = StoryboardUpdater.CreateForPlayback(objects);
            var frame = new StoryboardFrame();
            foreach (var t in new float[] { 0, 10, 65, 90, 100, 100.01f, 150, 165, 165.01f, 200, 0, 40 })
            {
                if (t == 90)
                    trigger.Trig(t);
                player.Update(t, frame);
                var expected = objects.Where(o => o.FrameStartTime <= t && t <= o.FrameEndTime).OrderBy(o => o.Z).ToArray();
                Assert.Equal(expected.Length, frame.Count);
                for (var i = 0; i < expected.Length; i++)
                {
                    Assert.Same(expected[i], player.UpdatingStoryboardObjects[i]);
                    Assert.Same(player, expected[i].CurrentUpdater);
                }
                if (t == 150)
                {
                    Assert.Contains(sprite, player.UpdatingStoryboardObjects);
                    Assert.Equal(204, sprite.Color.W);
                }
            }
            Assert.False(trigger.Trigged);
            Assert.False(sprite.IsVisible);
        }
        finally
        {
            TriggerListener.DefaultListener.Remove(sprite);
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

    private sealed class CustomFade : FadeCommand
    {
        public override void ApplyValue(StoryboardObject obj, float value) => obj.Color.W = 42;
    }

    [Fact]
    public void FrameSnapshotsMatchValueCommandsAndDoNotAliasLaterUpdates()
    {
        static List<StoryboardObject> Create()
        {
            var sprite = new StoryboardObject { Z = 1, FrameStartTime = 0, FrameEndTime = 500, ImageFilePath = "a" };
            sprite.AddCommand(new MoveCommand { StartTime = 10, EndTime = 300, StartValue = new Vector(5, 9),
                EndValue = new Vector(83, -50), Easing = EasingTypes.OutBack });
            sprite.AddCommand(new FadeCommand { EndTime = 20, EndValue = 1 });
            sprite.AddCommand(new FadeCommand { StartTime = 400, EndTime = 500, StartValue = 1 });
            sprite.AddCommand(new RotateCommand { EndTime = 450, EndValue = 4, Easing = EasingTypes.InSine });
            sprite.AddCommand(new ColorCommand { StartTime = 40, EndTime = 140, StartValue = ByteVec4.Full,
                EndValue = new ByteVec4(70, 150, 220, 0), Easing = EasingTypes.InOutQuad });
            sprite.AddCommand(new VectorScaleCommand { EndTime = 300, StartValue = new Vector(-2, 1),
                EndValue = new Vector(1, 4) });
            sprite.AddCommand(new AdditiveBlendCommand { StartTime = 40, EndTime = 200 });
            sprite.AddCommand(new HorizonFlipCommand { StartTime = 50, EndTime = 60 });

            var custom = new StoryboardObject { Z = 2, FrameStartTime = 0, FrameEndTime = 500, ImageFilePath = "b" };
            custom.AddCommand(new CustomFade { EndTime = 50, StartValue = 1 });
            custom.AddCommand(new MoveXCommand { StartTime = 40, EndTime = 100, EndValue = 180 });
            custom.AddCommand(new MoveXCommand { StartTime = 60, EndTime = 90, EndValue = 80 });
            custom.AddCommand(new MoveYCommand { StartTime = 20, EndTime = 20, EndValue = 75 });
            custom.AddCommand(new ScaleCommand { EndTime = 50, EndValue = 3 });
            return [sprite, custom];
        }

        var reference = new StoryboardUpdater(Create());
        var updater = StoryboardUpdater.CreateForPlayback(Create());
        var saved = new StoryboardFrame();
        updater.Update(0, saved);
        var frame = new StoryboardFrame();
        foreach (var time in new[] { 0, 10, 20, 40, 50, 59.5f, 60, 85, 90, 200, 400, 460, 500, 501, 70, 0, 75 })
        {
            reference.Update(time);
            updater.Update(time, frame);
            Assert.Equal(reference.UpdatingStoryboardObjects.Count, frame.Count);
            for (var i = 0; i < frame.Count; i++)
            {
                var expected = reference.UpdatingStoryboardObjects[i];
                var actual = frame.Sprites[i];
                Assert.Equal(expected.ImageFilePath, actual.ImageFilePath);
                Assert.Equal(expected.Postion, actual.Position);
                Assert.Equal(expected.Scale, actual.Scale);
                Assert.Equal(expected.Color, actual.Color);
                Assert.Equal(expected.Rotate, actual.Rotate);
                Assert.Equal(expected.IsAdditive, actual.IsAdditive);
                Assert.Equal(expected.IsHorizonFlip, actual.IsHorizonFlip);
            }
        }
        Assert.Equal(0, saved.Sprites[0].Color.W);
        Assert.Equal(255, frame.Sprites[0].Color.W);
        Assert.Equal(42, frame.Sprites[1].Color.W);
    }

    [Fact]
    public void ConstantChannelsSurviveActivationSeeksAndAnimatedAlpha()
    {
        var sprite = new StoryboardObject { FrameStartTime = 10, FrameEndTime = 90, ImageFilePath = "fixed" };
        var tint = new ByteVec4(17, 86, 240, 0);
        sprite.AddCommand(new ColorCommand { StartTime = 35, EndTime = 65, StartValue = tint, EndValue = tint });
        sprite.AddCommand(new ScaleCommand { StartTime = 25, EndTime = 75, StartValue = 2, EndValue = 2 });
        sprite.AddCommand(new AdditiveBlendCommand { StartTime = 10, EndTime = 90 });
        sprite.AddCommand(new FadeCommand { StartTime = 10, EndTime = 90, EndValue = 1 });
        var playback = StoryboardUpdater.CreateForPlayback([sprite]);
        var frame = new StoryboardFrame();
        foreach (var time in new[] { 0, 10, 45, 90, 91, 80, 35, 9, 25, 90 })
        {
            playback.Update(time, frame);
            if (time < 10 || time > 90)
            {
                Assert.Equal(0, frame.Count);
                continue;
            }

            var sample = frame.Sprites[0];
            Assert.Equal(new Vector(2, 2), sample.Scale);
            Assert.True(sample.IsAdditive);
            Assert.Equal(new ByteVec4(17, 86, 240, (byte)((time - 10) / 80f * 255)), sample.Color);
#if DEBUG
            Assert.Equal(4, sprite.ExecutedCommands.Count);
#endif
        }
        Assert.Equal(4, sprite.CommandMap.Count);
    }

    [Fact]
    public void ChannelReductionPreservesOverwritesAndPairedConstants()
    {
        static StoryboardObject Create()
        {
            var sprite = new StoryboardObject { FrameStartTime = 0, FrameEndTime = 100, ImageFilePath = "mixed" };
            sprite.AddCommand(new ScaleCommand { EndTime = 100, EndValue = 2 });
            sprite.AddCommand(new VectorScaleCommand { EndTime = 100, StartValue = new Vector(3, 4),
                EndValue = new Vector(3, 4) });
            sprite.AddCommand(new FadeCommand { EndTime = 20, StartValue = 0.5f, EndValue = 0.5f });
            sprite.AddCommand(new FadeCommand { StartTime = 60, EndTime = 100, StartValue = 1, EndValue = 1 });
            sprite.AddCommand(new RotateCommand { StartTime = 30, EndTime = 30, EndValue = 2 });
            sprite.AddCommand(new ColorCommand { EndTime = 100, StartValue = new ByteVec4(240, 0, 10, 0),
                EndValue = new ByteVec4(0, 255, 90, 0), Easing = EasingTypes.OutBack });
            sprite.AddCommand(new AdditiveBlendCommand { StartTime = 20, EndTime = 60 });
            return sprite;
        }

        var reference = new StoryboardUpdater([Create()]);
        var playback = StoryboardUpdater.CreateForPlayback([Create()]);
        foreach (var time in new[] { 0, 20, 30, 30.1f, 59.9f, 60, 61, 100, 40, 80 })
        {
            reference.Update(time);
            playback.Update(time);
            var expected = reference.UpdatingStoryboardObjects[0];
            var actual = playback.UpdatingStoryboardObjects[0];
            Assert.Equal((expected.Scale, expected.Color, expected.Rotate, expected.IsAdditive),
                (actual.Scale, actual.Color, actual.Rotate, actual.IsAdditive));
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
    public void AdjustedBackgroundUsesCompiledCommandsWithoutFrameAllocations()
    {
        var background = new StoryboardBackgroundObject();
        background.CalculateAndApplyBaseFrameTime();
        background.AdjustScale(960);
        var updater = StoryboardUpdater.CreateForPlayback([background]);
        var frame = new StoryboardFrame(1);
        updater.Update(0, frame);
        updater.Update(1000, frame);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 300; i++)
            updater.Update(i, frame);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(1, frame.Count);
        Assert.Equal(0.5f, frame.Sprites[0].Scale.X);
        Assert.Equal(255, frame.Sprites[0].Color.W);
    }

    [Fact]
    public void BackgroundInitializedAfterPlaybackIndexKeepsDynamicVisibility()
    {
        var background = new StoryboardBackgroundObject();
        background.CalculateAndApplyBaseFrameTime();
        var updater = StoryboardUpdater.CreateForPlayback([background]);
        updater.Update(0);
        Assert.Equal(0, background.Color.W);
        background.AdjustScale(960);
        updater.Update(100);
        Assert.Equal(255, background.Color.W);
        Assert.Equal(0.5f, background.Scale.X);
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
