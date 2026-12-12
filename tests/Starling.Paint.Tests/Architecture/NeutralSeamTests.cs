// SPDX-License-Identifier: Apache-2.0
using System.Reflection;
using AwesomeAssertions;
using Starling.Paint.Backend;

namespace Starling.Paint.Tests.Architecture;

[TestClass]
public sealed class NeutralSeamTests
{
    [TestMethod]
    public void Seam_types_expose_only_renderer_neutral_types()
    {
        var asm = typeof(IPaintBackend).Assembly;
        AssertNeutralSignatures(asm.GetTypes().Where(IsContractType));
    }

    internal static void AssertNeutralSignatures(IEnumerable<Type> types)
    {
        var leaks = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var t in types)
        {
            if (t.Name.StartsWith('<'))
            {
                continue; // compiler-generated
            }

            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

            foreach (var c in t.GetConstructors(F))
            {
                foreach (var p in c.GetParameters())
                {
                    Record(leaks, t, ".ctor", p.ParameterType);
                }
            }

            foreach (var m in t.GetMethods(F))
            {
                Record(leaks, t, m.Name, m.ReturnType);
                foreach (var p in m.GetParameters())
                {
                    Record(leaks, t, m.Name, p.ParameterType);
                }
            }

            foreach (var pr in t.GetProperties(F))
            {
                Record(leaks, t, pr.Name, pr.PropertyType);
            }

            foreach (var fl in t.GetFields(F))
            {
                Record(leaks, t, fl.Name, fl.FieldType);
            }
        }

        leaks.Should().BeEmpty("a second backend must not depend on Vello or third-party drawing types");
    }

    /// <summary>
    /// The renderer-neutral contract a second backend implements/consumes: the
    /// scene records (DisplayList namespace) and the backend interfaces.
    /// Adapter-internal helper classes (caches,
    /// offscreen layers) are NOT contract — they live behind the seam.
    /// </summary>
    private static bool IsContractType(Type t)
    {
        return t.Namespace == "Starling.Paint.DisplayList"
            || (t.Namespace == "Starling.Paint.Backend" && !t.IsNested && t.IsInterface);
    }

    private static void Record(SortedSet<string> leaks, Type owner, string member, Type t)
    {
        foreach (var r in Flatten(t))
        {
            var ns = r.Namespace ?? string.Empty;
            if (ns.StartsWith("Starling.Paint.Vello", StringComparison.Ordinal)
                || (ns == "Starling.Paint.Backend" && r.Name.StartsWith("Vello", StringComparison.Ordinal))
                || (!r.IsGenericParameter && ns != "System" && !ns.StartsWith("System.", StringComparison.Ordinal)
                    && !ns.StartsWith("Starling.", StringComparison.Ordinal)))
            {
                leaks.Add($"{owner.Name}.{member} => {r.FullName}");
            }
        }
    }

    private static IEnumerable<Type> Flatten(Type t)
    {
        if (t.HasElementType) { foreach (var e in Flatten(t.GetElementType()!)) { yield return e; } yield break; }
        yield return t;
        if (t.IsGenericType)
        {
            foreach (var a in t.GetGenericArguments())
            {
                foreach (var e in Flatten(a))
                {
                    yield return e;
                }
            }
        }
    }
}
