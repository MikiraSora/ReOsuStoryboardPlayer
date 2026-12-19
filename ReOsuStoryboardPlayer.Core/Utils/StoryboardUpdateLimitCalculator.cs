using ReOsuStoryboardPlayer.Core.Base;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReOsuStoryboardPlayer.Core.Utils
{
    public static class StoryboardUpdateLimitCalculator
    {
        /// <summary>
        /// 计算最大同时执行物件数量
        /// </summary>
        /// <param name="objects"></param>
        /// <returns></returns>
        public static int CalculateMaxUpdatingObjectsCount(this IEnumerable<StoryboardObject> objects)
        {
            // Sort starts before ends at equal times. A sprite still draws on its last frame.
            var timeline = new List<long>(objects.TryGetNonEnumeratedCount(out var count) ? count * 2 : 0);
            foreach (var obj in objects)
            {
                if (obj.FrameStartTime > obj.FrameEndTime)
                    continue;
                timeline.Add((long)obj.FrameStartTime * 2);
                timeline.Add((long)obj.FrameEndTime * 2 + 1);
            }
            timeline.Sort();

            var current = 0;
            var max = 0;
            foreach (var stamp in timeline)
            {
                current += (stamp & 1) == 0 ? 1 : -1;
                max = Math.Max(max, current);
            }
            return max;
        }
    }
}
