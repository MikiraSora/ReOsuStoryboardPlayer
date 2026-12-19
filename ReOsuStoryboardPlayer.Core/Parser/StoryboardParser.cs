using System.Collections.Generic;
using System.Linq;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.Optimzer;
using ReOsuStoryboardPlayer.Core.Optimzer.DefaultOptimzer;
using ReOsuStoryboardPlayer.Core.Parser.Collection;
using ReOsuStoryboardPlayer.Core.Parser.Reader;
using ReOsuStoryboardPlayer.Core.Parser.Stream;

namespace ReOsuStoryboardPlayer.Core.Parser;

/// <summary>Parses storyboard events and establishes the playback order across .osu and .osb files.</summary>
public static class StoryboardParser
{
    public static List<StoryboardObject> Read(OsuFileReader reader, int optimizationLevel = 2857)
    {
        var variables = new VariableCollection(new VariableReader(reader).EnumValues());
        var events = new EventReader(reader, variables);
        var objects = new StoryboardReader(events).EnumValues().ToList();
        objects.RemoveAll(static obj => obj == null);

        foreach (var obj in objects)
            obj.CalculateAndApplyBaseFrameTime();

        DefaultOptimizers.Apply(optimizationLevel, objects);
        return objects;
    }

    // Register only when parsing text. Existing users may have registered their own optimizers.
    private static class DefaultOptimizers
    {
        static DefaultOptimizers()
        {
            StoryboardOptimzerManager.AddOptimzer<RuntimeOptimzer>();
            StoryboardOptimzerManager.AddOptimzer<ParserStaticOptimzer>();
            StoryboardOptimzerManager.AddOptimzer<ConflictCommandRecoverOptimzer>();
        }

        public static void Apply(int level, List<StoryboardObject> objects)
            => StoryboardOptimzerManager.Optimze(level, objects);
    }

    /// <summary>
    /// Sorts each input by source line and assigns Z in layer order, with .osu events
    /// preceding .osb events in the same layer.
    /// </summary>
    public static List<StoryboardObject> CombineLayers(List<StoryboardObject> osu, List<StoryboardObject> osb)
    {
        osu.Sort(static (a, b) => a.FileLine.CompareTo(b.FileLine));
        osb.Sort(static (a, b) => a.FileLine.CompareTo(b.FileLine));
        var result = new List<StoryboardObject>(osu.Count + osb.Count);
        foreach (var layer in System.Enum.GetValues<Layer>())
        {
            Append(osu, layer, false);
            Append(osb, layer, true);
        }
        return result;

        void Append(List<StoryboardObject> source, Layer layer, bool fromOsb)
        {
            foreach (var obj in source)
            {
                if (obj.layer != layer)
                    continue;
                obj.FromOsbFile = fromOsb;
                obj.Z = result.Count;
                result.Add(obj);
            }
        }
    }
}
