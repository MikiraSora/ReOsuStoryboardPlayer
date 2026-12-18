using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.PrimitiveValue;
using ReOsuStoryboardPlayer.Core.Utils;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReOsuStoryboardPlayer.Core.Parser.CommandParser.ValueCommandParser
{
    public class VectorCommandParser<CMD> : IValueCommandParser<Vector, CMD>, ISingleCommandParser where CMD : ValueCommand<Vector>, new()
    {
        Command ISingleCommandParser.ParseSingle(ReadOnlySpan<char> line, ReadOnlySpan<Range> fields,
            int startTime, int endTime)
        {
            var start = new Vector(float.Parse(line[fields[4]]), float.Parse(line[fields[5]]));
            var end = fields.Length == 6 ? start : new Vector(float.Parse(line[fields[6]]), float.Parse(line[fields[7]]));
            return Create(line[fields[1]], startTime, endTime, start, end);
        }

        public override int ParamCount => 2;

        public override Vector ConvertValue(IEnumerable<string> p) => new Vector(p.First().ToSigle(), p.Last().ToSigle());
    }
}
