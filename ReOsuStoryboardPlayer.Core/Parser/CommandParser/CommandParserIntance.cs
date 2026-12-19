using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.Commands.Group;
using ReOsuStoryboardPlayer.Core.Commands.Group.Trigger;
using ReOsuStoryboardPlayer.Core.Parser.CommandParser.ValueCommandParser;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReOsuStoryboardPlayer.Core.Parser.CommandParser
{
    internal interface ISingleCommandParser
    {
        int ParamCount { get; }
        Command ParseSingle(ReadOnlySpan<char> line, ReadOnlySpan<Range> fields, int startTime, int endTime);
    }

    public class CommandParserIntance
    {
        public static IEnumerable<Command> Parse(string command_line) => Parse(command_line.Split(','));

        public static IEnumerable<Command> Parse(IEnumerable<string> data_arr)
        {
            var parser = Resolve(data_arr.First().TrimStart(' ', '_'));
            foreach (var cmd in parser.Parse(data_arr))
                yield return cmd;
        }

        // Most value lines contain just one start/end pair. Keep the original
        // parser for chained values, groups, and commands that expand on load.
        internal static Command TryParseSingle(ReadOnlySpan<char> line)
        {
            // A colour with two RGB values uses ten fields. The extra slot
            // distinguishes longer lines without truncating the final field.
            Span<Range> fields = stackalloc Range[11];
            var count = line.Split(fields, ',');
            if (count is < 5 or > 10)
                return null;

            var parser = Resolve(line[fields[0]].TrimStart(" _"));
            if (parser is not ISingleCommandParser single ||
                parser is SplitableMoveCommandParser or SplitableScaleCommandParser)
                return null;

            var width = single.ParamCount;
            if (count != 4 + width && count != 4 + 2 * width)
                return null;

            // 保持旧解析器的读取顺序。先读起止时间，再读起止值，最后才解析缓动。
            // 空结束时间等于开始时间，显式写出的 0 或更早的时间必须保留。
            var startTime = int.Parse(line[fields[2]]);
            var end = line[fields[3]];
            var endTime = end.IsWhiteSpace() ? startTime : int.Parse(end);
            return single.ParseSingle(line, fields[..count], startTime, endTime);
        }

        private static ICommandParser Resolve(ReadOnlySpan<char> name) => name switch
        {
            "M" => CommandParserIntance<MoveCommand>.Instance,
            "S" => CommandParserIntance<ScaleCommand>.Instance,
            "V" => CommandParserIntance<VectorScaleCommand>.Instance,
            "MX" => CommandParserIntance<MoveXCommand>.Instance,
            "MY" => CommandParserIntance<MoveYCommand>.Instance,
            "R" => CommandParserIntance<RotateCommand>.Instance,
            "F" => CommandParserIntance<FadeCommand>.Instance,
            "P" => CommandParserIntance<StateCommand>.Instance,
            "L" => CommandParserIntance<LoopCommand>.Instance,
            "C" => CommandParserIntance<ColorCommand>.Instance,
            "T" => CommandParserIntance<TriggerCommand>.Instance,
            _ => throw new Exception("Unknown command event:" + name.ToString())
        };
    }

    public class CommandParserIntance<COMMAND> where COMMAND : Command
    {
        private static ICommandParser _instance;

        public static ICommandParser Instance
        {
            get
            {
                if (_instance==null)
                    _instance=CreateCommandParserIntance();
                return _instance;
            }
        }

        private static ICommandParser CreateCommandParserIntance()
        {
            switch (typeof(COMMAND).Name)
            {
                case "FadeCommand":
                    return new FloatCommandParser<FadeCommand>();

                case "MoveXCommand":
                    return new FloatCommandParser<MoveXCommand>();

                case "MoveYCommand":
                    return new FloatCommandParser<MoveYCommand>();

                case "RotateCommand":
                    return new FloatCommandParser<RotateCommand>();

                case "ScaleCommand":
                    return Setting.EnableSplitMoveScaleCommand ? new SplitableScaleCommandParser() : new FloatCommandParser<ScaleCommand>();

                case "MoveCommand":
                    return Setting.EnableSplitMoveScaleCommand ? new SplitableMoveCommandParser() : new VectorCommandParser<MoveCommand>();

                case "VectorScaleCommand":
                    return new VectorCommandParser<VectorScaleCommand>();

                case "ColorCommand":
                    return new ByteVec4CommandParser<ColorCommand>();

                case "LoopCommand":
                    return new LoopCommandParser();

                case "TriggerCommand":
                    return new TriggerCommandParser();

                case "StateCommand":
                case "AdditiveBlendCommand":
                case "HorizonFlipCommand":
                case "VerticalFlipCommand":
                    return new ParameterCommandParser();

                default:
                    throw new Exception("Unknown command name:"+typeof(COMMAND).Name);
            }
        }
    }
}
