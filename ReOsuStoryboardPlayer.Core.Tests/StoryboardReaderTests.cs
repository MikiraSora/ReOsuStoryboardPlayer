using System;
using System.Linq;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.Commands.Group;
using ReOsuStoryboardPlayer.Core.Commands.Group.Trigger;
using ReOsuStoryboardPlayer.Core.Optimzer.DefaultOptimzer;
using ReOsuStoryboardPlayer.Core.Parser;
using ReOsuStoryboardPlayer.Core.Parser.Collection;
using ReOsuStoryboardPlayer.Core.Parser.CommandParser;
using ReOsuStoryboardPlayer.Core.Parser.Reader;
using Xunit;

namespace ReOsuStoryboardPlayer.Core.Tests;

public class StoryboardReaderTests
{
    [Theory]
    [InlineData(" F,0,10,,1")]
    [InlineData("_MX,2,-50,80,-120,25")]
    [InlineData(" MY,1,40, ,155")]
    [InlineData(" S,0,15,25,2,3")]
    [InlineData(" R,3,40,20,-2,3E-2")]
    [InlineData(" M,0,0,,320,240")]
    [InlineData("_M,1,20,100,1,2,-3,4")]
    [InlineData(" V,0,15,20,2,3")]
    [InlineData(" V,2,15,20,2,3,4,5")]
    [InlineData(" C,0,100,,0,255,70")]
    [InlineData(" C,1,100,250,1,2,3,254,255,0")]
    [InlineData(" F,3,0,40,1,0,1,0")]
    [InlineData(" M,2,5,15,1,2,3,4,5,6")]
    [InlineData(" C,0,0,10,0,1,2,3,4,5,6,7,8")]
    public void TextReaderMatchesTokenParser(string line)
    {
        var expected = CommandParserIntance.Parse(line.Split(',')).Cast<ValueCommand>().ToArray();
        var actual = new StoryboardReader(null).ParseCommands([line], 27);
        Assert.Equal(expected.Length, actual.Count);
        for (var i = 0; i < expected.Length; i++)
        {
            var value = Assert.IsAssignableFrom<ValueCommand>(actual[i]);
            Assert.Equal(28, value.RelativeLine);
            Assert.Equal(expected[i].GetType(), value.GetType());
            Assert.Equal(expected[i].StartTime, value.StartTime);
            Assert.Equal(expected[i].EndTime, value.EndTime);
            Assert.Equal(expected[i].Easing, value.Easing);
            Assert.Equal(expected[i].GetStartValue(), value.GetStartValue());
            Assert.Equal(expected[i].GetEndValue(), value.GetEndValue());
        }
    }

    [Fact]
    public void NestedCommandsPreserveLineNumbersAndLoopBoundaries()
    {
        var commands = new StoryboardReader(null).ParseCommands([
            " L,100,3", "  MX,0,10,30,2,4,6", "__MY,0,10,50,3,6",
            " P,0,90,,A", " L,500,2", "  F,0,0,50,0,1"
        ], 1000);
        Assert.Equal(3, commands.Count);
        var first = Assert.IsType<LoopCommand>(commands[0]);
        Assert.Equal(110, first.StartTime);
        Assert.Equal(230, first.EndTime);
        Assert.Equal(2, first.SubCommands[Event.MoveX].Count);
        Assert.Equal(1002, first.SubCommands[Event.MoveX][1].RelativeLine);
        Assert.Equal(1003, first.SubCommands[Event.MoveY][0].RelativeLine);
        Assert.IsType<AdditiveBlendCommand>(commands[1]);
        var last = Assert.IsType<LoopCommand>(commands[2]);
        Assert.Equal(600, last.EndTime);
        Assert.Equal(1006, last.SubCommands[Event.Fade][0].RelativeLine);
    }

    [Fact]
    public void VariablesAreExpandedBeforeReadingValues()
    {
        var variables = new VariableCollection([new StoryboardVariable { Name = "$xy", Value = "80,90" }]);
        var events = new EventReader(null, variables);
        var reader = new StoryboardReader(events);
        var commands = reader.ParseCommands([events.LineProcessVariable(" M,0,50,60,$xy,100,130")], 0);
        var move = Assert.IsType<MoveCommand>(Assert.Single(commands));
        Assert.Equal(80, move.StartValue.X);
        Assert.Equal(90, move.StartValue.Y);
        Assert.Equal(130, move.EndValue.Y);
    }

    [Fact]
    public void AdjacentSegmentsWithDifferentSlopesStaySeparate()
    {
        var obj = new StoryboardObject();
        obj.AddCommandRange(new StoryboardReader(null).ParseCommands([" MX,0,0,10,0,1,9"], 0));
        var count = 0;
        new ParserStaticOptimzer().CombineCommands([obj], ref count);
        Assert.Equal(0, count);
        Assert.Equal(2, obj.CommandMap[Event.MoveX].Count);
    }

    [Fact]
    public void ExplicitZeroAndReversedTimesAreNotClamped()
    {
        // 旧版曾针对 357161 尝试钳制，后因 511637 撤销。只有空字段才沿用开始时间。
        var commands = new StoryboardReader(null).ParseCommands([
            " F,0,20,,1", " F,0,20,0,1,0", " MX,0,20,10,1,2,3"
        ], 10);
        Assert.Equal(new[] { (20, 20), (20, 0), (20, 10), (10, 0) },
            commands.Select(c => (c.StartTime, c.EndTime)).ToArray());
        Assert.Equal(new long[] { 11, 12, 13, 13 }, commands.Select(c => c.RelativeLine).ToArray());
    }

    [Fact]
    public void EqualTimeCommandsReachTheTimelineInFileOrder()
    {
        // 解析时不去重、不排序。旧时间轴插入第二条同起止时间的命令时，会插在第一条前面。
        var commands = new StoryboardReader(null).ParseCommands([
            " F,0,100,,0", " S,0,100,,2", " F,0,100,,1"
        ], 20);
        Assert.Equal(new long[] { 21, 22, 23 }, commands.Select(c => c.RelativeLine).ToArray());
        var obj = new StoryboardObject();
        obj.AddCommandRange(commands);
        var fades = obj.CommandMap[Event.Fade];
        Assert.Equal(2, fades.Count);
        Assert.Same(commands[2], fades[0]);
        Assert.Same(commands[0], fades[1]);
    }

    [Fact]
    public void TriggerAndLoopKeepSeparateChildrenInSourceOrder()
    {
        var commands = new StoryboardReader(null).ParseCommands([
            "  F,0,0,10,0,1", " T,HitSound,500,900,7", "  F,0,0,30,0,1,0",
            " L,100,2", "__MX,0,20,70,3,4", " F,0,10,15,1,0"
        ], 0);
        Assert.Equal(3, commands.Count);
        var trigger = Assert.IsType<TriggerCommand>(commands[0]);
        Assert.Equal(7, trigger.GroupID);
        Assert.Equal(60, trigger.CostTime);
        Assert.Equal(2, trigger.SubCommands[Event.Fade].Count);
        Assert.Equal(3, trigger.SubCommands[Event.Fade][1].RelativeLine);
        var loop = Assert.IsType<LoopCommand>(commands[1]);
        Assert.Equal(120, loop.StartTime);
        Assert.Equal(220, loop.EndTime);
        Assert.Equal(5, loop.SubCommands[Event.MoveX][0].RelativeLine);
        Assert.Equal(6, commands[2].RelativeLine);
    }

    [Fact]
    public void SubstitutionsFollowOccurrencesInTheOriginalLine()
    {
        var events = new EventReader(null, new VariableCollection([
            new StoryboardVariable { Name = "$a", Value = "$b" },
            new StoryboardVariable { Name = "$b", Value = "42" }
        ]));
        Assert.Equal("$b", events.LineProcessVariable("$a"));
        Assert.Equal("42,42", events.LineProcessVariable("$a,$b"));
        Assert.Equal("42,$b", events.LineProcessVariable("$b,$a"));
    }

    [Theory]
    [InlineData(" F,x,2147483648,0,x", typeof(OverflowException))]
    [InlineData(" M,x,1,2147483648,x,0", typeof(OverflowException))]
    [InlineData(" C,x,0,1,2147483648,0,0", typeof(OverflowException))]
    [InlineData(" F,2147483648,1,1,x", typeof(FormatException))]
    public void ReadTimesBeforeValuesAndValuesBeforeEasing(string line, Type firstError)
    {
        Assert.Throws(firstError, () => new StoryboardReader(null).ParseCommands([line], 0));
    }

    [Fact]
    public void InvalidNumbersStillFailParsing()
    {
        Assert.Throws<FormatException>(() => new StoryboardReader(null).ParseCommands([" F,0,10,20,invalid"], 0));
    }
}
