using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.Utils;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReOsuStoryboardPlayer.Core.Parser.CommandParser.ValueCommandParser
{
    public class FloatCommandParser<CMD> : IValueCommandParser<float, CMD>, ISingleCommandParser where CMD : ValueCommand<float>, new()
    {
        Command ISingleCommandParser.ParseSingle(ReadOnlySpan<char> line, ReadOnlySpan<Range> fields,
            int startTime, int endTime)
        {
            var start = float.Parse(line[fields[4]]);
            var end = fields.Length == 5 ? start : float.Parse(line[fields[5]]);
            return Create(line[fields[1]], startTime, endTime, start, end);
        }

        public override int ParamCount => 1;

        public override float ConvertValue(IEnumerable<string> p) => p.First().ToSigle();
    }
}
