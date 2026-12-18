using System;
using System.IO;
using CommunityToolkit.HighPerformance.Buffers;
using ReOsuStoryboardPlayer.Core.Serialization;

namespace ReOsuStoryboardPlayer.Core.Base
{
    public class StoryboardAnimation : StoryboardObject
    {
        public string FrameBaseImagePath, FrameFileExtension;
        public int FrameCount;

        public float FrameDelay;

        public LoopType LoopType;

        private int prev_frame_index = -2857;

        public override void Update(float current_time)
        {
            base.Update(current_time);
            UpdateFrame(current_time, null);
        }

        public string GetFramePath(int index) => FrameBaseImagePath + index + FrameFileExtension;

        internal void UpdateFrame(float time, string[] paths)
        {
            var frame = (time - FrameStartTime) / FrameDelay;
            var index = Math.Max(0, (int)(LoopType == LoopType.LoopForever
                ? frame % FrameCount
                : Math.Min(frame, FrameCount - 1)));
            if (paths != null)
                ImageFilePath = paths[index];
            else if (prev_frame_index != index)
                ImageFilePath = StringPool.Shared.GetOrAdd(GetFramePath(index));
            prev_frame_index = index;
        }

        public override void OnSerialize(BinaryWriter stream, StringCacheTable cache)
        {
            base.OnSerialize(stream, cache);

            FrameCount.OnSerialize(stream);
            FrameDelay.OnSerialize(stream);
            FrameBaseImagePath.OnSerialize(stream);
            FrameFileExtension.OnSerialize(stream);
            ((byte) LoopType).OnSerialize(stream);
        }

        public override void OnDeserialize(BinaryReader stream, StringCacheTable cache)
        {
            base.OnDeserialize(stream, cache);

            FrameCount.OnDeserialize(stream);
            FrameDelay.OnDeserialize(stream);
            FrameBaseImagePath = StringPool.Shared.GetOrAdd(stream.ReadString());
            FrameFileExtension = StringPool.Shared.GetOrAdd(stream.ReadString());
            LoopType = (LoopType) stream.ReadByte();
        }

        public override bool Equals(StoryboardObject other)
        {
            return base.Equals(other) && other is StoryboardAnimation;
        }
    }
}
