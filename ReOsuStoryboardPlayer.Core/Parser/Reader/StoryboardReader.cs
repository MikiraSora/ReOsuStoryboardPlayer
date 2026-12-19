using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.HighPerformance.Buffers;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Commands;
using ReOsuStoryboardPlayer.Core.Commands.Group;
using ReOsuStoryboardPlayer.Core.Parser.Base;
using ReOsuStoryboardPlayer.Core.Parser.CommandParser;
using ReOsuStoryboardPlayer.Core.PrimitiveValue;
using ReOsuStoryboardPlayer.Core.Utils;

namespace ReOsuStoryboardPlayer.Core.Parser.Reader
{
    public class StoryboardReader : IReader<StoryboardObject>
    {
        private readonly ParallelOptions parallel_options = new ParallelOptions
            {MaxDegreeOfParallelism = Setting.UpdateThreadCount};

        public StoryboardReader(EventReader reader)
        {
            Reader = reader;
        }

        public EventReader Reader { get; }

        public IEnumerable<StoryboardObject> EnumValues()
        {
            return Reader.EnumValues().Select(p => ParsePacket(p));
        }

        private StoryboardObject ParsePacket(StoryboardPacket packet)
        {
            //try
            {
                var Storyboard_object = ParseObjectLine(packet.ObjectLine);

                if (Storyboard_object != null)
                {
                    Storyboard_object.FileLine = packet.ObjectFileLine;

                    BuildCommandMapAndSetup(Storyboard_object, packet.CommandLines);
                }

                Reader.ReturnPacket(ref packet);
                return Storyboard_object;
            }
            /*
            catch (Exception e)
            {
                Log.Debug($"Cant parse Storyboard packet.{e.Message}");
                return null;
            }*/
        }

        #region Packet Parse

        public StoryboardObject ParseObjectLine(string line)
        {
            StoryboardObject obj = null;

            var data_arr = line.Split(',');

            if (!Enum.TryParse<StoryboardObjectType>(data_arr[0], true, out var obj_type) ||
                !(obj_type == StoryboardObjectType.Background || obj_type == StoryboardObjectType.Animation ||
                  obj_type == StoryboardObjectType.Sprite))
            {
                Log.Warn("Unknown/Unsupport Storyboard object type:" + data_arr[0]);
                return null;
            }

            switch (obj_type)
            {
                case StoryboardObjectType.Background:
                    obj = new StoryboardBackgroundObject();
                    break;

                case StoryboardObjectType.Sprite:
                    obj = new StoryboardObject();
                    break;

                case StoryboardObjectType.Animation:
                    obj = new StoryboardAnimation();
                    break;
            }

            if (!(obj is StoryboardBackgroundObject))
            {
                obj.layer = (Layer) Enum.Parse(typeof(Layer), data_arr[1]);

                obj.OriginOffset = AnchorConvert.Convert((Anchor) Enum.Parse(typeof(Anchor), data_arr[2]));

                obj.ImageFilePath =
                    StringPool.Shared.GetOrAdd(data_arr[3].Trim().Trim('\"').Replace("/", "\\").ToLower());

                var baseX = data_arr[4].ToSigle();
                var baseY = data_arr[5].ToSigle();
                var basePosition = new Vector(baseX, baseY);
                obj.BaseTransformResetAction += x => x.Postion = basePosition;

                if (obj is StoryboardAnimation animation)
                    ParseStoryboardAnimation(animation, data_arr);
            }
            else
            {
                //For background object
                obj.ImageFilePath =
                    StringPool.Shared.GetOrAdd(data_arr[2].Trim().Trim('\"').Replace("/", "\\").ToLower());

                // Older .osu backgrounds can omit both offsets.
                var position = data_arr.Length > 4
                    ? new Vector(data_arr[3].ToSigle(), data_arr[4].ToSigle())
                    : Vector.Zero;

                if (position != Vector.One)
                    obj.BaseTransformResetAction += x => x.Postion = position + new Vector(320, 240);
            }

            return obj;
        }

        private void ParseStoryboardAnimation(StoryboardAnimation animation, string[] sprite_param)
        {
            var dot_position = animation.ImageFilePath.LastIndexOf('.');
            animation.FrameFileExtension = StringPool.Shared.GetOrAdd(animation.ImageFilePath.Substring(dot_position));
            animation.FrameBaseImagePath =
                StringPool.Shared.GetOrAdd(animation.ImageFilePath.Replace(animation.FrameFileExtension, string.Empty));

            animation.FrameCount = sprite_param[6].ToInt();

            animation.FrameDelay = sprite_param[7].ToSigle();

            animation.LoopType = (LoopType) Enum.Parse(typeof(LoopType), sprite_param[8]);
        }

        private void BuildCommandMapAndSetup(StoryboardObject obj, List<string> lines)
        {
            var list =
                lines.Count >= Setting.ParallelParseCommandLimitCount && Setting.ParallelParseCommandLimitCount != 0
                    ? ParallelParseCommands(lines, obj.FileLine)
                    : ParseCommands(lines, obj.FileLine);

            obj.AddCommandRange(list);
        }

        public List<Command> ParseCommands(List<string> lines, long base_line)
        {
            var commands = new List<Command>();
            GroupCommand current = null;
            foreach (var line in lines)
            {
                base_line++;
                // 一行可展开成多条指令。它们共用行号，须按原顺序加入命令组。
                var sub = line.StartsWith("  ") || line.StartsWith("__");
                var single = CommandParserIntance.TryParseSingle(line);
                if (single != null)
                    Add(single, sub);
                else
                    foreach (var cmd in CommandParserIntance.Parse(line))
                        Add(cmd, sub);
            }

            current?.UpdateSubCommand();
            return commands;

            void Add(Command cmd, bool sub)
            {
                cmd.RelativeLine = base_line;
                if (sub)
                {
                    //如果是子命令的话就要添加到当前Group
                    // 没有当前组时忽略孤立的子命令，不把它提升到顶层。
                    current?.AddSubCommand(cmd);
                    return;
                }

                // 先切换当前组，再结算上一组。循环的起点和时长取决于完整的子命令列表。
                var previous = current;
                current = cmd as GroupCommand;
                if (current != previous)
                    previous?.UpdateSubCommand();
                commands.Add(cmd);
            }
        }

        public IEnumerable<Command> ParallelParseCommands(List<string> lines, long base_line)
        {
            var result_list = new ConcurrentBag<(long index, Command[] cmds, bool is_sub)>();

            Parallel.For(0, lines.Count, parallel_options, i =>
            {
                var file_line = i + base_line;
                var line = lines[i];
                var data_arr = line.Split(',');
                var is_sub_cmds = data_arr.First().StartsWith("  ") || data_arr.First().StartsWith("__");

                var temp_list = CommandParserIntance.Parse(data_arr).ToArray();

                foreach (var c in temp_list)
                    c.RelativeLine = file_line;

                result_list.Add((file_line, temp_list, is_sub_cmds));
            });

            var result = result_list.SelectMany(p => p.cmds.Select(cmd => (p.index, cmd, p.is_sub)))
                .OrderBy(z => z.index);
            var sub_cmds = result.Where(x => x.is_sub);
            var groups = result.Where(x => x.cmd is GroupCommand && !x.is_sub).Select(x => x.cmd)
                .OfType<GroupCommand>();
            var fin_list = result.Except(sub_cmds.Where(sub_cmd =>
            {
                var r = groups.LastOrDefault(z => z.RelativeLine < sub_cmd.index);

                r?.AddSubCommand(sub_cmd.cmd);

                //return true and this sub_command will be removed (from main commands)
                return true;
            })).Select(p => p.cmd).ToList();

            foreach (var group in groups)
                group.UpdateSubCommand();

            return fin_list;
        }

        #endregion Packet Parse
    }
}
