using System;
using System.Collections.Generic;
using ReOsuStoryboardPlayer.Core.Base;
using ReOsuStoryboardPlayer.Core.PrimitiveValue;

namespace ReOsuStoryboardPlayer.Core.Kernel;

/// <summary>A reusable, ordered snapshot. A renderer can consume it while the next frame is evaluated.</summary>
public sealed class StoryboardFrame(int capacity = 0)
{
    internal StoryboardSprite[] Buffer = new StoryboardSprite[capacity];
    public int Count { get; private set; }
    public ReadOnlySpan<StoryboardSprite> Sprites => Buffer.AsSpan(0, Count);

    internal void Prepare(int count)
    {
        if (count > Buffer.Length)
            Buffer = new StoryboardSprite[Math.Max(count, Math.Max(64, Buffer.Length * 2))];
        Count = count;
    }

    public void CopyFrom(List<StoryboardObject> objects)
    {
        Prepare(objects.Count);
        for (var i = 0; i < Count; i++)
            Buffer[i] = new StoryboardSprite(objects[i]);
    }
}

/// <summary>Only the evaluated values, without references to mutable objects or command timelines.</summary>
public readonly struct StoryboardSprite(StoryboardObject obj)
{
    public readonly string ImageFilePath = obj.ImageFilePath;
    public readonly Vector Position = obj.Postion;
    public readonly Vector Scale = obj.Scale;
    public readonly HalfVector OriginOffset = obj.OriginOffset;
    public readonly float Rotate = obj.Rotate;
    public readonly ByteVec4 Color = obj.Color;
    public readonly bool IsAdditive = obj.IsAdditive;
    public readonly bool IsHorizonFlip = obj.IsHorizonFlip;
    public readonly bool IsVerticalFlip = obj.IsVerticalFlip;
}
