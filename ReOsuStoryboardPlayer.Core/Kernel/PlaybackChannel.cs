using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.PrimitiveValue;

namespace ReOsuStoryboardPlayer.Core.Kernel;

// Most channels contain one value or a pair (fade in/out). Copy their values once
// so that evaluation walks adjacent data instead of following command references.
internal readonly struct PlaybackChannel
{
    private readonly CommandTimeline timeline;
    private readonly Command command;
    private readonly int start, end;
    private readonly Event type;
    private readonly EasingTypes easing;
    private readonly Vector origin, delta;
    public readonly bool HasNext;

    public PlaybackChannel(CommandTimeline timeline)
    {
        this.timeline = timeline;
        type = Event.Unknown;
    }

    public PlaybackChannel(Command cmd, bool hasNext)
    {
        command = cmd;
        start = cmd.StartTime;
        end = cmd.EndTime;
        HasNext = hasNext;
        var kind = cmd.GetType();
        if (cmd is FloatValueCommand f && (kind == typeof(FadeCommand) || kind == typeof(ScaleCommand) ||
            kind == typeof(RotateCommand) || kind == typeof(MoveXCommand) || kind == typeof(MoveYCommand)))
        {
            type = cmd.Event;
            easing = f.Easing;
            origin.X = f.StartValue;
            delta.X = f.EndValue - f.StartValue;
        }
        else if (cmd is VectorValueCommand v && (kind == typeof(MoveCommand) || kind == typeof(VectorScaleCommand)))
        {
            type = cmd.Event;
            easing = v.Easing;
            origin = v.StartValue;
            delta = v.EndValue - v.StartValue;
        }
        else if (kind == typeof(AdditiveBlendCommand))
            type = Event.AdditiveBlend;
        else if (kind == typeof(ColorCommand))
        {
            type = Event.Color;
            easing = ((ColorCommand)cmd).Easing;
        }
        else
            type = Event.Unknown;
    }

    public bool Started(float time) => time >= start;

    public void Apply(StoryboardObject obj, float time)
    {
        if (type == Event.Unknown)
        {
            var selected = command ?? timeline.PickCommand(time);
            if (selected != null)
                obj.ExecuteCommand(selected, time);
            return;
        }
#if DEBUG
        obj.MarkCommandExecuted(command);
#endif
        if (type == Event.AdditiveBlend)
        {
            obj.IsAdditive = start == end || (time >= start && time <= end);
            return;
        }
        var progress = ValueCommand.Progress(time, start, end, easing);
        switch (type)
        {
            case Event.Move: obj.Postion = origin + delta * progress; break;
            case Event.Fade: obj.Color.W = (byte)((origin.X + delta.X * progress) * 255); break;
            case Event.Scale: obj.Scale.X = obj.Scale.Y = origin.X + delta.X * progress; break;
            case Event.Rotate: obj.Rotate = origin.X + delta.X * progress; break;
            case Event.MoveX: obj.Postion.X = origin.X + delta.X * progress; break;
            case Event.MoveY: obj.Postion.Y = origin.X + delta.X * progress; break;
            case Event.VectorScale: obj.Scale = origin + delta * progress; break;
            case Event.Color:
                var c = (ColorCommand)command;
                c.ApplyValue(obj, c.CalculateValue(progress));
                break;
        }
    }
}
