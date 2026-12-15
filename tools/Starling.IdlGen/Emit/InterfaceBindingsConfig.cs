// SPDX-License-Identifier: Apache-2.0
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Starling.IdlGen.Emit;

/// <summary>An IDL interface and the C# type that implements it.</summary>
public sealed record InterfaceImplementation(string Name, string Implementation)
{
    // Preserve an existing prototype chain when intermediate interfaces are absent.
    public string? Parent { get; init; }

    // Standalone installers can preserve their Object.prototype fallback.
    public bool AllowMissingParent { get; init; }
}

/// <summary>Members that the generator adds to an interface that a hand-written
/// installer defines.</summary>
public sealed record InterfaceExtension(string Interface, IReadOnlyList<string> Members)
{
    // Some existing members are exposed on a broader prototype than their IDL owner.
    public string? Target { get; init; }
}

public sealed record InterfaceInstanceMembers(string Interface, string Implementation, IReadOnlyList<string> Members)
{
    public IReadOnlyList<string>? GetterOnly { get; init; }
}

public sealed record ExoticInterface(string Interface, string Implementation)
{
    public string? SupportedNames { get; init; }
    public string? NamedGetter { get; init; }

    /// <summary>The implementation method behind an anonymous indexed getter.</summary>
    public string? IndexedGetter { get; init; }

    /// <summary>The implementation method that an anonymous indexed setter
    /// calls with the converted value and the index.</summary>
    public string? IndexedSetter { get; init; }
}

/// <summary>The content of <c>Data/interface-bindings.json</c>: what every
/// group shares.</summary>
public sealed record InterfaceBindingsShared
{
    /// <summary>The namespaces of the implementation types and of their
    /// extension members.</summary>
    public required IReadOnlyList<string> Namespaces { get; init; }

    /// <summary>Interfaces that a hand-written installer defines and that
    /// <c>DomWrappers</c> wraps. A generated member can take or return them.</summary>
    public required IReadOnlyList<InterfaceImplementation> EventTargets { get; init; }

    public IReadOnlyList<InterfaceImplementation>? ExternalInterfaces { get; init; }
}

/// <summary>The content of one file in <c>Data/interface-bindings/</c>: the
/// interfaces that one generated class installs. A member key is
/// "Interface.member".</summary>
public sealed record InterfaceBindingsGroup
{
    /// <summary>The generated class is <c>{Name}Bindings</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The interfaces that the group defines in full. A parent in the
    /// same group comes before its children.</summary>
    public required IReadOnlyList<InterfaceImplementation> Interfaces { get; init; }

    public required IReadOnlyList<InterfaceExtension> Extensions { get; init; }

    // Existing singleton and value objects keep own members and captured receivers.
    public IReadOnlyList<InterfaceInstanceMembers>? InstanceMembers { get; init; }

    public IReadOnlyList<ExoticInterface>? Exotics { get; init; }

    public IReadOnlyList<string>? Namespaces { get; init; }

    public IReadOnlyList<string>? Callbacks { get; init; }

    /// <summary>Implementation identifiers for members whose C# and IDL names differ.</summary>
    public IReadOnlyDictionary<string, string>? ImplementedAs { get; init; }

    /// <summary>Interfaces whose constructor passes the associated Document of
    /// the global object as the first argument.</summary>
    public required IReadOnlyList<string> AssociatedDocumentConstructors { get; init; }

    /// <summary>Operations that a hand-written partial method binds, because it
    /// needs the realm or script values.</summary>
    public required IReadOnlyList<string> EscapeHatches { get; init; }

    /// <summary>Escape-hatch operations that receive the raw script arguments
    /// although every argument converts, because the hatch must see a value
    /// before the IDL conversion, such as a Trusted Types value that another
    /// specification adds to a <c>DOMString</c> argument.</summary>
    public IReadOnlyList<string>? RawArguments { get; init; }

    /// <summary>Members this group omits. Another installer can supply them.</summary>
    public required IReadOnlyList<string> NotImplemented { get; init; }

    /// <summary>Interfaces whose implementation has <c>IsContextLost()</c>. While
    /// it returns true, each operation without <c>[WebGLHandlesContextLoss]</c>
    /// returns the default value of its return type (WebGL 1.0 §5.14).</summary>
    public IReadOnlyList<string>? WebGLContextLossInterfaces { get; init; }
}

/// <summary>The shared data and every group. A group sees the interfaces of the
/// other groups as types that its members can take or return.</summary>
public sealed record InterfaceBindingsConfig
{
    /// <summary>Checks that the groups do not overlap.</summary>
    /// <exception cref="InvalidOperationException">Two groups have the same
    /// name or define the same interface.</exception>
    public InterfaceBindingsConfig(InterfaceBindingsShared shared, IReadOnlyList<InterfaceBindingsGroup> groups)
    {
        if (groups.GroupBy(g => g.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } group)
        {
            throw new InvalidOperationException($"{group.Key}: two interface binding groups have this name.");
        }

        if (groups.SelectMany(g => g.Interfaces).GroupBy(i => i.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } iface)
        {
            throw new InvalidOperationException($"{iface.Key}: two interface binding groups define this interface.");
        }

        Shared = shared;
        Groups = groups;
    }

    public InterfaceBindingsShared Shared { get; }

    public IReadOnlyList<InterfaceBindingsGroup> Groups { get; }

    /// <summary>Reads <c>Data/interface-bindings.json</c> and each file in
    /// <c>Data/interface-bindings/</c>, in file name order.</summary>
    public static InterfaceBindingsConfig Load(string repoRoot)
    {
        string data = Path.Combine(repoRoot, "tools", "Starling.IdlGen", "Data");
        var shared = Read(Path.Combine(data, "interface-bindings.json"), InterfaceBindingsConfigJson.Default.InterfaceBindingsShared);
        var groups = Directory.EnumerateFiles(Path.Combine(data, "interface-bindings"), "*.json")
            .Order(StringComparer.Ordinal)
            .Select(path => Read(path, InterfaceBindingsConfigJson.Default.InterfaceBindingsGroup))
            .ToList();
        return new InterfaceBindingsConfig(shared, groups);
    }

    private static T Read<T>(string path, JsonTypeInfo<T> type) =>
        JsonSerializer.Deserialize(File.ReadAllText(path), type)
        ?? throw new InvalidOperationException($"{path}: the file is empty.");
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InterfaceBindingsShared))]
[JsonSerializable(typeof(InterfaceBindingsGroup))]
[JsonSerializable(typeof(string))]
internal sealed partial class InterfaceBindingsConfigJson : JsonSerializerContext;
