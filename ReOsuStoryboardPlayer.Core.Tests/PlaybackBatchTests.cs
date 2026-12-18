using System;
using System.Collections.Generic;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.Commands.Group;
using ReOsuStoryboardPlayer.Core.Kernel;
using ReOsuStoryboardPlayer.Core.PrimitiveValue;
using Xunit;

namespace ReOsuStoryboardPlayer.Core.Tests;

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
