using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.Utils;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReOsuStoryboardPlayer.Core.Parser.CommandParser
{
    public abstract class IValueCommandParser<T, CMD> : ICommandParser where CMD : ValueCommand<T>, new()
    {
        public abstract int ParamCount { get; }

        public Command Parse(IEnumerable<string> data_arr, int StartTime, int EndTime, T StartValue, T EndValue)
        {
            var command = new CMD();
            return Initialize(command, data_arr.ElementAt(1).ToInt(), StartTime, EndTime, StartValue, EndValue);
        }

        internal static CMD Create(ReadOnlySpan<char> easing, int start, int end, T from, T to)
        {
            var command = new CMD();
            return Initialize(command, int.Parse(easing), start, end, from, to);
        }

        private static CMD Initialize(CMD command, int easing, int start, int end, T from, T to)
        {
            command.Easing = (EasingTypes)easing;
            if (Setting.FunReverseEasing)
                command.Easing = Interpolation.GetReverseEasing(command.Easing);

            command.StartTime = start;
            command.EndTime = end;
            command.StartValue = from;
            command.EndValue = to;

            // osu! 兼容性要求保留反向时间。不要交换起止时间，也不要恢复下面已撤销的钳制。
            /*
            //????? fix for \357161 -> L30921..
            //????? discard for \511637 -> L81497..
            //爽了难免
            if (command.StartTime > command.EndTime)
                command.StartTime = command.EndTime;
            */

            return command;
        }

        public abstract T ConvertValue(IEnumerable<string> p);

        public virtual IEnumerable<Command> Parse(IEnumerable<string> data_arr)
        {
            int start_time = data_arr.ElementAt(2).ToInt();
            int end_time = string.IsNullOrWhiteSpace(data_arr.ElementAt(3)) ? start_time : data_arr.ElementAt(3).ToInt();
            // 多段指令沿用第一段的有符号时长，下一段从上一段的终点开始。
            int time_duration = end_time-start_time;

            int loop_count = (data_arr.Count()-4-ParamCount)/ParamCount;
            loop_count=loop_count==0 ? 1 : loop_count;

            for (int i = 0; i<loop_count; i++)
            {
                end_time=start_time+time_duration;

                int pick_base = 4+ParamCount*i;
                T start_value = ConvertValue(data_arr.Skip(pick_base).Take(ParamCount));
                pick_base+=ParamCount;
                T end_value = pick_base>=data_arr.Count() ? start_value : ConvertValue(data_arr.Skip(pick_base).Take(ParamCount));

                var command = Parse(data_arr, start_time, end_time, start_value, end_value);
                yield return command;

                start_time=end_time;
            }
        }
    }
}
