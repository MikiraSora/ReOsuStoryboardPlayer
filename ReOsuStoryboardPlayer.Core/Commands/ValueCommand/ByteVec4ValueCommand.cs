using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.PrimitiveValue;
using ReOsuStoryboardPlayer.Core.Serialization;
using System;
using System.IO;

namespace ReOsuStoryboardPlayer.Core.Commands
{
    public class ColorCommand : ValueCommand<ByteVec4>
    {
        public ColorCommand() => Event=Event.Color;

        public override void ApplyValue(StoryboardObject @object, ByteVec4 value)
        {
            @object.Color.X=value.X;
            @object.Color.Y=value.Y;
            @object.Color.Z=value.Z;
        }

        public override ByteVec4 CalculateValue(float normalize_value) =>
            Interpolate(StartValue, EndValue, normalize_value);

        internal static ByteVec4 Interpolate(ByteVec4 start, ByteVec4 end, float progress) => new()
        {
            X = (byte)Math.Clamp(start.X + (end.X - start.X) * progress, 0f, 255f),
            Y = (byte)Math.Clamp(start.Y + (end.Y - start.Y) * progress, 0f, 255f),
            Z = (byte)Math.Clamp(start.Z + (end.Z - start.Z) * progress, 0f, 255f)
        };

        public override void OnSerialize(BinaryWriter stream, StringCacheTable cache)
        {
            base.OnSerialize(stream, cache);

            StartValue.OnSerialize(stream, cache);
            EndValue.OnSerialize(stream, cache);
        }

        public override void OnDeserialize(BinaryReader stream, StringCacheTable cache)
        {
            base.OnDeserialize(stream, cache);

            StartValue.OnDeserialize(stream, cache);
            EndValue.OnDeserialize(stream, cache);
        }
    }
}
