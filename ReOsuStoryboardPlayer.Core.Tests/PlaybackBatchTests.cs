using System;
using System.Collections.Generic;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.Commands.Group;
using ReOsuStoryboardPlayer.Core.Kernel;
using ReOsuStoryboardPlayer.Core.PrimitiveValue;
using Xunit;

namespace ReOsuStoryboardPlayer.Core.Tests;

// Constructing or rewinding an updater resets the process-wide trigger listener.
[Collection("Storyboard playback")]
public class PlaybackBatchTests
{
    private sealed class CustomSprite : StoryboardObject
    {
        public override void Update(float time)
        {
            base.Update(time);
            Postion.X = -time;
        }
    }

    [Theory]
    [InlineData(EasingTypes.None)]
    [InlineData(EasingTypes.OutBack)]
    [InlineData(EasingTypes.InOutQuad)]
    public void SharedColorsAndInstantFadesRespectSeeksAndZOrder(EasingTypes easing)
    {
        List<StoryboardObject> Build()
        {
            var sprites = new List<StoryboardObject>();
            for (var i = 0; i < 69; i++)
            {
                var sprite = new StoryboardObject { Z = i, FrameStartTime = 5, FrameEndTime = 500 };
                sprite.AddCommand(new FadeCommand { StartTime = 5, EndTime = 90, EndValue = 1 });
                sprite.AddCommand(new FadeCommand { StartTime = 402, EndTime = 500, StartValue = 1 });
                sprite.AddCommand(new ColorCommand
                {
                    StartTime = 50, EndTime = 420, Easing = easing,
                    StartValue = new ByteVec4((byte)i, 255, 0, 255),
                    EndValue = new ByteVec4((byte)(255 - i), (byte)i, 255, 0)
                });
                var loop = new LoopCommand { StartTime = 10 + i, LoopCount = 3 };
                loop.AddSubCommand(new MoveXCommand { EndTime = 60, EndValue = i, Easing = EasingTypes.Out });
                loop.AddSubCommand(new MoveYCommand { EndTime = 60, EndValue = -i, Easing = EasingTypes.In });
                loop.AddSubCommand(new MoveXCommand { StartTime = 60, EndTime = 120, StartValue = i });
                loop.AddSubCommand(new MoveYCommand { StartTime = 60, EndTime = 120, StartValue = -i });
                loop.UpdateSubCommand();
                sprite.AddCommand(loop);
                sprites.Add(sprite);
            }

            sprites.Add(new CustomSprite { Z = 70, FrameStartTime = 4, FrameEndTime = 100 });
            for (var i = 0; i < 67; i++)
            {
                var instant = 50 + i * 17 % 71;
                var sprite = new StoryboardObject { Z = 71 + i, FrameStartTime = 4, FrameEndTime = 270 };
                sprite.AddCommand(new FadeCommand { StartTime = instant, EndTime = instant, EndValue = 1 });
                sprite.AddCommand(new ScaleCommand { EndTime = 500, StartValue = 2, EndValue = 2 });
                sprites.Add(sprite);
            }
            return sprites;
        }

        Compare(Build, [0, 4, 5, 49, 50, 50, 50.0001f, 67, 68, 69.5f, 70, 100, 120, 129.999f, 130,
            143, 270, 270.01f, 370, 370.125f, 402, 411, 499, 500, 501, 270, 67, 67.01f, 2, 68, 120, 500]);
    }

    [Fact]
    public void MultipleLoopsAndDenseKeysPreserveFractionalPositions()
    {
        static List<StoryboardObject> Build()
        {
            var sprite = new StoryboardObject { Z = 0, FrameStartTime = 0, FrameEndTime = 800 };
            var axes = new LoopCommand { StartTime = 11, LoopCount = 3 };
            axes.AddSubCommand(new MoveXCommand { EndTime = 100, EndValue = 200 });
            axes.AddSubCommand(new MoveYCommand { EndTime = 100, EndValue = 50 });
            axes.UpdateSubCommand();
            sprite.AddCommand(axes);
            var scale = new LoopCommand { StartTime = 33, LoopCount = 4 };
            for (var i = 0; i < 5; i++)
                scale.AddSubCommand(new ScaleCommand { StartTime = i * 13, EndTime = i * 13 + 11,
                    StartValue = i, EndValue = i + 1, Easing = EasingTypes.Out });
            scale.UpdateSubCommand();
            sprite.AddCommand(scale);

            var line = new StoryboardObject { Z = 1, FrameStartTime = 0, FrameEndTime = 800 };
            for (var i = 0; i < 8; i++)
            {
                var start = 7 + i * 64;
                line.AddCommand(new MoveCommand { StartTime = start, EndTime = start + 64,
                    StartValue = new Vector(-32 + i * 8, 16 - i), EndValue = new Vector(-24 + i * 8, 15 - i) });
                line.AddCommand(new RotateCommand { StartTime = start, EndTime = start + 64,
                    StartValue = i == 4 ? 10 : i, EndValue = i + 1 });
                line.AddCommand(new FadeCommand { StartTime = start, EndTime = start + 64,
                    StartValue = .5f, EndValue = .5f });
            }
            return [sprite, line];
        }
        Compare(Build, [0, 7, 7.00001f, 11, 33, 44, 45, 46, 71, 103, 111, 120, 159, 199, 263,
            263.125f, 285, 310.99f, 311, 311.01f, 519, 800, 7.2f, 40, 195, 195.1f, 763, 205]);
    }

    [Fact]
    public void IndependentFadeLoopsKeepTheirOwnPhasesAndActiveRanks()
    {
        static List<StoryboardObject> Build()
        {
            var sprites = new List<StoryboardObject>();
            for (var i = 0; i < 143; i++)
            {
                var period = 19 + i % 11;
                var split = period / 2;
                var loop = new LoopCommand { StartTime = i % 7, LoopCount = 12 };
                loop.AddSubCommand(new FadeCommand { EndTime = split, StartValue = .8f, EndValue = .1f });
                loop.AddSubCommand(new FadeCommand
                {
                    StartTime = split, EndTime = period, StartValue = .1f, EndValue = i / 150f,
                    Easing = i == 66 ? EasingTypes.Out : EasingTypes.None
                });
                loop.UpdateSubCommand();
                var sprite = new StoryboardObject { Z = i, FrameStartTime = loop.StartTime, FrameEndTime = loop.EndTime };
                sprite.AddCommand(loop);
                sprites.Add(sprite);
            }
            return sprites;
        }

        Compare(Build, [-1, 0, 1, 5, 9, 9.5f, MathF.BitDecrement(19), 19, MathF.BitIncrement(19), 25, 115.5f,
            227.9f, 228, 228.01f, 231, 299, 350, 390, 350, 19, 19, 0, 223.5f, 32.25f]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PhasedMotionAndSharedScaleRespectLoopBoundariesAndDistinctKeys(bool rotate)
    {
        List<StoryboardObject> Build()
        {
            var sprites = new List<StoryboardObject>();
            for (var i = 0; i < 109; i++)
            {
                var sprite = new StoryboardObject { Z = i, FrameStartTime = i % 13, FrameEndTime = 321 - i % 30 };
                sprite.AddCommand(new FadeCommand { StartTime = 4, EndTime = 40, EndValue = .75f });
                sprite.AddCommand(new FadeCommand { StartTime = 265, EndTime = i % 2 == 0 ? 265 : 288, StartValue = .75f });
                var move = new LoopCommand { StartTime = 11 + i % 7, LoopCount = 4 };
                for (var k = 0; k < 2; k++)
                {
                    move.AddSubCommand(new MoveXCommand { StartTime = 31 * k, EndTime = 31 * (k + 1),
                        StartValue = k * i, EndValue = 72 - k, Easing = k == 0 ? EasingTypes.In : EasingTypes.Out });
                    move.AddSubCommand(new MoveYCommand { StartTime = 31 * k, EndTime = 31 * (k + 1),
                        StartValue = 10 - k, EndValue = i + k, Easing = k == 0 ? EasingTypes.Out : EasingTypes.In });
                }
                if (rotate)
                    move.AddSubCommand(new RotateCommand { EndTime = 62, StartValue = i * .12f, EndValue = -2.5f });
                move.UpdateSubCommand();
                sprite.AddCommand(move);
                if (rotate)
                {
                    sprite.AddCommand(new AdditiveBlendCommand { StartTime = 10, EndTime = 225 });
                    sprite.AddCommand(new VectorScaleCommand { StartValue = new Vector(1, 1), EndValue = new Vector(1, 1) });
                    var size = new LoopCommand { StartTime = 38, LoopCount = 4 };
                    size.AddSubCommand(new VectorScaleCommand { EndTime = 50, Easing = EasingTypes.In,
                        StartValue = new Vector(.3f, 1), EndValue = new Vector(1, i == 52 ? .9f : .7f) });
                    size.UpdateSubCommand();
                    sprite.AddCommand(size);
                    sprite.AddCommand(new VectorScaleCommand { StartTime = 241, EndTime = 278,
                        StartValue = new Vector(2, 3), EndValue = new Vector(4, 1) });
                }
                sprites.Add(sprite);
            }
            return sprites;
        }

        Compare(Build, [0, 7, 10, 11, 13, 13.7f, 38, 41.99f, 42, 42.001f, 69, 73, 115.125f, 222.5f,
            225, 238, 241, MathF.BitDecrement(259), 259, MathF.BitIncrement(259), 265, 265.01f, 302, 330, 205, 0, 77]);
    }

    private sealed class OffsetPosition : Command
    {
        public override void Execute(StoryboardObject obj, float time) => obj.Postion += new Vector(3, -7);
    }

    private static StoryboardObject CreateMovingSprite(Command extraInLoop = null)
    {
        var sprite = new StoryboardObject { FrameEndTime = 250 };
        var loop = new LoopCommand { StartTime = 10, LoopCount = 2 };
        loop.AddSubCommand(new MoveXCommand { EndTime = 100, EndValue = 100 });
        loop.AddSubCommand(new MoveYCommand { EndTime = 100, EndValue = -50 });
        if (extraInLoop != null)
            loop.AddSubCommand(extraInLoop);
        loop.UpdateSubCommand();
        sprite.AddCommand(loop);
        return sprite;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PairedMotionRunsAfterMoveAndBeforeCustomCommands(bool insideLoop)
    {
        List<StoryboardObject> Build()
        {
            var offset = new OffsetPosition { Event = Event.Unknown, EndTime = 100 };
            var sprite = CreateMovingSprite(insideLoop ? offset : null);
            sprite.AddCommand(new MoveCommand { EndTime = 250, EndValue = new Vector(30, 20) });
            if (!insideLoop)
                sprite.AddCommand(offset);
            return [sprite];
        }

        Compare(Build, [0, 10, 35.5f, 110, 160, 210, 211, 60]);
    }

    [Fact]
    public void CustomEventOrderCanPlaceACommandBetweenTheAxes()
    {
        static List<StoryboardObject> Build()
        {
            static int Order(Event e) => e == Event.MoveY ? int.MaxValue : (int)e;
            var sprite = CreateMovingSprite();
            sprite.CommandMap = new SortedDictionary<Event, CommandTimeline>(sprite.CommandMap,
                Comparer<Event>.Create((a, b) => Order(a).CompareTo(Order(b))));
            sprite.AddCommand(new OffsetPosition { Event = Event.Unknown, EndTime = 250 });
            return [sprite];
        }

        Compare(Build, [0, 35.5f, 210, 211, 60]);
    }

    [Fact]
    public void PairedMotionSurvivesFoldingConstantsOnBothSides()
    {
        static List<StoryboardObject> Build()
        {
            var sprite = CreateMovingSprite();
            sprite.AddCommand(new FadeCommand { StartValue = .5f, EndValue = .5f });
            var scale = new Vector(2, 3);
            sprite.AddCommand(new VectorScaleCommand { StartValue = scale, EndValue = scale });
            return [sprite];
        }

        Compare(Build, [0, 35.5f, 210, 211, 60]);
    }

    [Fact]
    public void InsertionsAndExpirationsPreserveUnchangedBitmapWords()
    {
        static List<StoryboardObject> Build()
        {
            var sprites = new List<StoryboardObject>();
            for (var i = 0; i < 389; i++)
            {
                var start = i >= 190 ? 0 : i % 64;
                var end = i >= 190 ? 500 : start + i % 17;
                var sprite = new StoryboardObject { Z = i, FrameStartTime = start, FrameEndTime = end };
                sprite.AddCommand(new MoveXCommand { EndTime = 500, EndValue = i });
                sprites.Add(sprite);
            }
            return sprites;
        }

        Compare(Build, [0, .001f, 1, 1.125f, 8, 15, 16, 17, 22, 30, 33, 45, 60, 62, 63, 64, 77, 88, 500, 501, 10, 70]);
    }

    [Fact]
    public void DenseOverlapsRespectGapsAndNestedKeysAcrossSeeks()
    {
        static List<StoryboardObject> Build()
        {
            var sprite = new StoryboardObject { FrameStartTime = -1, FrameEndTime = 4096 };
            for (var i = 0; i < 360; i++)
            {
                var start = i * 10;
                sprite.AddCommand(new VectorScaleCommand
                {
                    StartTime = start,
                    EndTime = start + (i % 13 == 0 ? 35 : i % 7 == 0 ? 5 : 11),
                    StartValue = new Vector(i, -i), EndValue = new Vector(i + 1, i + 2)
                });
            }
            return [sprite];
        }

        Compare(Build, [-1, 0, 9.99f, 10, 10.125f, 21, 69, 75, 76, MathF.BitDecrement(80), 80,
            MathF.BitIncrement(80), 1234, 3450, 3599.5f, 3602, 1850, 208, 206, 0, 17, 3500, 3512]);
    }

    [Fact]
    public void OverlayCacheStopsAtTimelineEndEvenWhenLastKeyHasReversedTimes()
    {
        static List<StoryboardObject> Build()
        {
            var obj = new StoryboardObject { FrameEndTime = 100 };
            obj.AddCommand(new FadeCommand { EndTime = 30, EndValue = .25f });
            obj.AddCommand(new FadeCommand { StartTime = 20, EndTime = 45, EndValue = .5f });
            obj.AddCommand(new FadeCommand { StartTime = 55, EndTime = 50, StartValue = .8f, EndValue = 1 });
            return [obj];
        }

        Compare(Build, [21, 44, 46, 49, 50, MathF.BitIncrement(50), 51, 54, 55, 56, 48, 52, 41]);
    }

    [Fact]
    public void OverlaysUseOriginalSelectionAtTiesGapsAndEndpoints()
    {
        static List<StoryboardObject> Build()
        {
            var obj = new StoryboardObject { FrameStartTime = -50, FrameEndTime = 200 };
            obj.AddCommand(new FadeCommand { EndTime = 35, StartValue = .1f, EndValue = .6f });
            obj.AddCommand(new FadeCommand { StartTime = 7, EndTime = 15, EndValue = .9f });
            obj.AddCommand(new FadeCommand { StartTime = 7, EndTime = 20, StartValue = .5f, EndValue = .7f });
            obj.AddCommand(new FadeCommand { StartTime = 50, EndTime = 50, StartValue = .35f, EndValue = 1 });
            obj.AddCommand(new FadeCommand { StartTime = 73, EndTime = 103, StartValue = .2f, EndValue = .8f });
            return [obj];
        }

        Compare(Build, [-1, 0, 1, 6, MathF.BitDecrement(7), 7, 7, MathF.BitIncrement(7), 8, 15, 15.01f, 18,
            20, 20.01f, 31, 35, 36, 49.99f, 50, 50.01f, 66, 73, 75, 103, 110, 8, 9, 0, 55, 44]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void MotionWorksWithOptionalOpacityAndNonlinearTurns(int fades)
    {
        List<StoryboardObject> Build()
        {
            var sprites = new List<StoryboardObject>();
            for (var i = 0; i < 64; i++)
            {
                var sprite = new StoryboardObject { Z = i, FrameStartTime = i / 2, FrameEndTime = 300 - i };
                var loop = new LoopCommand { StartTime = i, LoopCount = 3 };
                loop.AddSubCommand(new MoveXCommand { EndTime = 60, EndValue = i, Easing = EasingTypes.Out });
                loop.AddSubCommand(new MoveYCommand { EndTime = 60, EndValue = -i, Easing = EasingTypes.In });
                loop.AddSubCommand(new RotateCommand { EndTime = 60, EndValue = i * .5f, Easing = EasingTypes.InOutQuad });
                loop.UpdateSubCommand();
                sprite.AddCommand(loop);
                if (fades != 0)
                    sprite.AddCommand(new FadeCommand { StartTime = 5, EndTime = 90, EndValue = .85f, Easing = EasingTypes.InSine });
                sprites.Add(sprite);
            }
            return sprites;
        }

        Compare(Build, [0, 2, 4, 5, 6, 31.125f, 59.99f, 60, 65, 79.75f, 119.5f, 120, 180, 180.01f,
            220, 224, 243, 285, 310, 212, 2, 123]);
    }

    private static void Compare(Func<List<StoryboardObject>> create, float[] times)
    {
        var reference = new StoryboardUpdater(create());
        var playback = StoryboardUpdater.CreateForPlayback(create());
        var frame = new StoryboardFrame();
        for (var step = 0; step < times.Length; step++)
        {
            var time = times[step];
            reference.Update(time);
            if (step % 3 == 1)
                playback.Update(time);
            else
                playback.Update(time, frame);

            var expected = reference.UpdatingStoryboardObjects;
            Assert.Equal(expected.Count, playback.UpdatingStoryboardObjects.Count);
            if (step % 3 != 1)
                Assert.Equal(expected.Count, frame.Count);
            for (var i = 0; i < expected.Count; i++)
            {
                var a = expected[i];
                var b = playback.UpdatingStoryboardObjects[i];
                Assert.Equal((a.Z, a.IsVisible), (b.Z, b.IsVisible));
                Assert.Equal(new StoryboardSprite(a), new StoryboardSprite(b));
                if (step % 3 != 1)
                    Assert.Equal(new StoryboardSprite(a), frame.Sprites[i]);
            }
        }
    }
}
