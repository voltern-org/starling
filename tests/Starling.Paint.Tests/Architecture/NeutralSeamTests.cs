// SPDX-License-Identifier: Apache-2.0
using System.Reflection;
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Paint.Backend;

namespace Starling.Paint.Tests.Architecture;

/// <summary>
/// Guards the renderer-neutral seam: the contract types in
/// <c>Starling.Paint.Backend</c> and <c>.DisplayList</c> —
/// everything a non-ImageSharp backend (e.g. Vello) must implement against —
/// must not expose any SixLabors type in their member signatures. The ImageSharp
/// <i>adapter</i> implementations (types whose name starts with "ImageSharp") are
/// exempt; they are allowed to use SixLabors freely behind the seam.
/// </summary>
[TestClass]
public sealed class NeutralSeamTests
{
    [TestMethod]
    public void Shared_planning_and_submission_do_not_require_a_graphics_backend_or_pixel_buffer()
    {
        var asm = typeof(IRenderDevice<>).Assembly;
        var leaks = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var t in asm.GetTypes())
        {
            if (!IsContractType(t))
            {
                continue;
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
                if (m.IsSpecialName)
                {
                    continue; // property/event accessors covered below
                }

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

        leaks.Should().BeEmpty("devices must be able to consume plans without backend selection or pixel access");
    }

    /// <summary>
    /// The renderer-neutral contract a second backend implements/consumes: the
    /// scene records (DisplayList namespace) and the backend interfaces.
    /// Adapter-internal helper classes (caches,
    /// offscreen layers) are NOT contract — they live behind the seam.
    /// </summary>
    private static bool IsContractType(Type t)
    {
        if (t.Name.StartsWith("ImageSharp", StringComparison.Ordinal))
        {
            return false;
        }

        if (t.Name.StartsWith('<'))
        {
            return false; // compiler-generated
        }

        return IsSharedPlan(t) || t == typeof(RenderServices)
            || t.Namespace == "Starling.Paint.DisplayList"
            || (t.Namespace == "Starling.Paint.Backend" && !t.IsNested && t.IsInterface);
    }

    private static bool IsSharedPlan(Type type) => type == typeof(IRenderDevice<>) || type == typeof(RenderPlan)
        || type == typeof(RenderPass) || type == typeof(RenderClip);

    private static void Record(SortedSet<string> leaks, Type owner, string member, Type t)
    {
        foreach (var r in Flatten(t))
        {
            if ((r.Namespace ?? "").StartsWith("SixLabors", StringComparison.Ordinal)
                || IsSharedPlan(owner) && (r == typeof(RenderedBitmap) || r == typeof(BitmapView) || r == typeof(byte)
                    || r == typeof(PaintBackendKind) || r == typeof(PaintBackendSelector) || r == typeof(ImageSharpBackend)))
            {
                leaks.Add($"{owner.Name}.{member} => {r.Name}");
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
