using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.PrimitiveValue;
using ReOsuStoryboardPlayer.Core.Utils;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReOsuStoryboardPlayer.Core.Parser.CommandParser.ValueCommandParser
{
    public class ByteVec4CommandParser<CMD> : IValueCommandParser<ByteVec4, CMD>, ISingleCommandParser where CMD : ValueCommand<ByteVec4>, new()
    {
        Command ISingleCommandParser.ParseSingle(ReadOnlySpan<char> line, ReadOnlySpan<Range> fields,
            int startTime, int endTime)
        {
            static ByteVec4 Read(ReadOnlySpan<char> text, ReadOnlySpan<Range> rgb) => new(
                (byte)int.Parse(text[rgb[0]]), (byte)int.Parse(text[rgb[1]]), (byte)int.Parse(text[rgb[2]]), 0);

            var start = Read(line, fields[4..]);
            var end = fields.Length == 7 ? start : Read(line, fields[7..]);
            return Create(line[fields[1]], startTime, endTime, start, end);
        }

        public override int ParamCount => 3;

        public override ByteVec4 ConvertValue(IEnumerable<string> p) => new ByteVec4((byte)p.ElementAt(0).ToInt(), (byte)p.ElementAt(1).ToInt(), (byte)p.ElementAt(2).ToInt(), 0);
    }
}
