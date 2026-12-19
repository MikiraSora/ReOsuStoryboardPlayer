using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.Commands.Group;
using ReOsuStoryboardPlayer.Core.Utils;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReOsuStoryboardPlayer.Core.Optimzer.DefaultOptimzer
{
    /// <summary>
    /// 一般用于播放器的物件优化器，提升实现播放器的物件更新效率
    /// </summary>
    public class RuntimeOptimzer : OptimzerBase
    {
        public override void Optimze(int level, IEnumerable<StoryboardObject> Storyboard_objects)
        {
            if (level>=1)
            {
                int effect_count = 0;
                using (StopwatchRun.Count(() => "TrimFrameTime() optimze count:"+effect_count))
                    TrimFrameTime(Storyboard_objects, ref effect_count);

                effect_count=0;
                using (StopwatchRun.Count(() => "TrimInitalEffect() optimze count:"+effect_count))
                    TrimInitalEffect(Storyboard_objects, ref effect_count);
            }
        }

        /// <summary>
        /// 计算Fade时间轴，优化物件的FrameStartTime/EndTime，避免不必要的计算
        /// 点名批评 -> 181957
        ///
        ///
        ///Sprite,Foreground,Centre,"sb\light.png",320,240
        /// S,0,0,,0.22        <----Non-optimze obj.FrameStartTime
        /// MX,0,0,,278
        /// F,0,126739,,0            <----Kill by Optimzer
        /// F,0,208016,,0.7,1           <----Actual obj.FrameStartTime
        /// C,0,208016,,255,255,255
        /// P,0,208016,,A
        /// MY,0,208016,209286,520,-40   <----Actual obj.FrameEndTime
        ///
        /// </summary>
        /// <param name="Storyboard_objects"></param>
        /// <param name="effect_count"></param>
        public void TrimFrameTime(IEnumerable<StoryboardObject> Storyboard_objects, ref int effect_count)
        {
            var t = 0;
            ParallelableForeachExecutor.Foreach(true, Storyboard_objects, obj => {
                if (obj==null
                    ||obj is StoryboardAnimation  //qnmd
                    ||!obj.CommandMap.TryGetValue(Event.Fade, out var fade_list)
                    ||fade_list.Count==0
                    ||fade_list.Overlay
                    ||fade_list.Count<=1
                    )
                    return;

                var first_fade = fade_list[0] as FadeCommand;

                if (first_fade!=null)
                {
                    FadeCommand front_fade = null;

                    if ((first_fade.EndTime==0||first_fade.StartTime==first_fade.EndTime) //是否为立即命令（dutation=0）
                        &&first_fade.EndValue==0) //是否是隐藏的
                    {
                        if (fade_list[1] is FadeCommand second_fade)
                        {
                            front_fade=second_fade;
                        }
                    }
                    else if (first_fade.StartValue==0)
                    {
                        front_fade=first_fade;
                    }

                    if (front_fade!=null&&obj.FrameStartTime<=front_fade.StartTime)
                    {
                        var trigger_time = obj.ContainTrigger ? obj.CommandMap[Event.Trigger].Min(x => x.StartTime) : int.MaxValue;
                        var trim_start_time = Math.Min(trigger_time, front_fade.StartTime);

                        obj.BaseTransformResetAction+=x => x.FrameStartTime=trim_start_time;
                        obj.FrameStartTime=trim_start_time;
                        Suggest(obj, $"FrameTime可优化成{front_fade.StartTime}");
                        t++;
                    }
                }

                var last_fade = fade_list[fade_list.Count - 1] as FadeCommand;

                if (last_fade!=null&&last_fade.EndValue==0)
                {
                    obj.FrameEndTime=last_fade.EndTime;
                    Suggest(obj, $"EndTime可优化成{last_fade.StartTime}.");
                    t++;
                }
            });

            effect_count=t;
        }

        /// <summary>
        /// 将时间轴单个立即命令直接应用到物件上，减少物件执行命令频率
        /// 点名批评 -> 181957
        ///
        ///Sprite,Foreground,Centre,"sb\light.png",320,240
        /// S,0,0,,0.22        <---- Set as Object.Scale inital value by Optimzer
        /// MX,0,0,,278        <---- Set as Object.Position.X inital value by Optimzer
        /// F,0,126739,,0
        /// F,0,208016,,0.7,1
        /// C,0,208016,,255,255,255
        /// P,0,208016,,A             <---- Set as Object.IsAdditive value by Optimzer
        /// MY,0,208016,209286,520,-40
        ///
        /// </summary>
        /// <param name="Storyboard_objects"></param>
        /// <param name="effect_count"></param>
        public void TrimInitalEffect(IEnumerable<StoryboardObject> Storyboard_objects, ref int effect_count)
        {
            static bool HasTrigger(CommandTimeline triggers, Event type)
            {
                if (triggers != null)
                    for (var i = 0; i < triggers.Count; i++)
                        if (triggers[i] is GroupCommand group && group.SubCommands.ContainsKey(type))
                            return true;
                return false;
            }

            static void ApplyOnReset(StoryboardObject obj, Command cmd)
                => obj.BaseTransformResetAction += target => cmd.Execute(target, cmd.EndTime + 1);

            var events = Enum.GetValues<Event>();
            var total = 0;
            ParallelableForeachExecutor.Foreach(true, Storyboard_objects, obj =>
            {
                obj.CommandMap.TryGetValue(Event.Trigger, out var triggers);
                var removed = 0;
                var cleanup = false;
                foreach (var pair in obj.CommandMap)
                {
                    var timeline = pair.Value;
                    cleanup |= timeline.Count == 0;
                    if (timeline.Count != 1 || HasTrigger(triggers, pair.Key))
                        continue;

                    var cmd = timeline[0];
                    if (cmd.EndTime > obj.FrameStartTime || cmd.StartTime != cmd.EndTime ||
                        cmd is not (ValueCommand or StateCommand))
                        continue;

                    timeline.Remove(cmd);
                    ApplyOnReset(obj, cmd);
                    cleanup = true;
                    removed++;
                }

                if (!cleanup)
                    return;
                foreach (var e in events)
                {
                    if (obj.CommandMap.TryGetValue(e, out var timeline) && timeline.Count == 0)
                    {
                        obj.CommandMap.Remove(e);
                        removed++;
                    }
                }
                System.Threading.Interlocked.Add(ref total, removed);
            });
            effect_count = total;
        }
    }
}
