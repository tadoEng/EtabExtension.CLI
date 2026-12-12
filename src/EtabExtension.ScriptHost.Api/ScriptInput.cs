// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace EtabExtension.ScriptHost.Api;

/// <summary>The read-only geometry and design inputs registered for this session.</summary>
public sealed class ScriptInput
{
    internal ScriptInput(JsonElement root)
    {
        Raw = root.Clone();
        var units = Raw.GetProperty("units");
        Units = (Text(units, "length"), Text(units, "force"));
        Sources = ReadArray(Raw, "sources", value => (Text(value, "path"), Text(value, "sha256")));
        Stories = ReadArray(Raw, "stories", value => value);
        Grids = ReadArray(Raw, "grids", value => value);
        Columns = ReadArray(Raw, "columns", value => new InputColumn(value));
        Walls = ReadArray(Raw, "walls", value => value);
        Slabs = ReadArray(Raw, "slabs", value => new InputSlab(value));
        Materials = ReadArray(Raw, "materials", value => value);
        Sections = ReadArray(Raw, "sections", value => value);
        Loads = Raw.TryGetProperty("loads", out var loads) ? loads : null;
        Extra = Raw.TryGetProperty("extra", out var extra) ? extra : null;
    }

    public JsonElement Raw { get; }
    public (string Length, string Force) Units { get; }
    public IReadOnlyList<(string Path, string Sha256)> Sources { get; }
    public IReadOnlyList<JsonElement> Stories { get; }
    public IReadOnlyList<JsonElement> Grids { get; }
    public IReadOnlyList<InputColumn> Columns { get; }
    public IReadOnlyList<JsonElement> Walls { get; }
    public IReadOnlyList<InputSlab> Slabs { get; }
    public IReadOnlyList<JsonElement> Materials { get; }
    public IReadOnlyList<JsonElement> Sections { get; }
    public JsonElement? Loads { get; }
    public JsonElement? Extra { get; }

    internal static string Text(JsonElement value, string name) =>
        value.GetProperty(name).GetString() ?? throw new JsonException($"inputs.{name} must be a string");

    internal static IReadOnlyList<T> ReadArray<T>(JsonElement root, string name, Func<JsonElement, T> read) =>
        root.TryGetProperty(name, out var value)
            ? Array.AsReadOnly(value.EnumerateArray().Select(read).ToArray())
            : Array.Empty<T>();
}

public sealed class InputColumn
{
    internal InputColumn(JsonElement value)
    {
        Id = ScriptInput.Text(value, "id");
        Story = ScriptInput.Text(value, "story");
        X = value.GetProperty("x").GetDouble();
        Y = value.GetProperty("y").GetDouble();
        Section = ScriptInput.Text(value, "section");
        Angle = value.GetProperty("angle").GetDouble();
    }

    public string Id { get; }
    public string Story { get; }
    public double X { get; }
    public double Y { get; }
    public string Section { get; }
    public double Angle { get; }
}

public sealed class InputSlab
{
    internal InputSlab(JsonElement value)
    {
        Story = ScriptInput.Text(value, "story");
        Polygon = ScriptInput.ReadArray(value, "polygon", point => (point[0].GetDouble(), point[1].GetDouble()));
    }

    public string Story { get; }
    public IReadOnlyList<(double X, double Y)> Polygon { get; }
}
