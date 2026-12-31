using System.Collections.Frozen;
using System.Globalization;
using SixLabors.Fonts;
using SixLabors.Fonts.WellKnownIds;
using System.Runtime.CompilerServices;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Layout.Text;
using CssFontFace = Starling.Css.FontLoading.FontFace;

namespace Starling.Paint;

/// <summary>
/// The descriptors a web font face is registered and matched with: its
/// family, <c>font-weight</c>, <c>font-stretch</c> and <c>font-style</c>
/// ranges, <c>unicode-range</c> (null covers every code point) and
/// <c>font-display</c>. An <c>auto</c> range is read from the font data.
/// </summary>
public sealed record WebFontFace(string Family, DeclaredFontFaceTraits Traits, UnicodeRangeSet? UnicodeRange, FontDisplay Display)
{
    public FontFaceSettings Settings { get; init; }
}

/// <summary>
/// Per-document registry of <c>@font-face</c>-declared typefaces. The
/// <c>FontFaceFetcher</c> in <c>Starling.Engine</c> populates this once
/// stylesheets have landed and their <c>url()</c> sources are fetched and
/// loaded. Every face of a family is kept with its descriptors, so faces
/// declared at weights 300, 400 and 500 stay three faces.
/// <para>
/// Text measurement and paint resolve fonts through <see cref="Selector"/>,
/// which snapshots the registered faces and is rebuilt after each change.
/// </para>
/// </summary>
/// <remarks>
/// Lookup is case-insensitive on the family name to match CSS family matching
/// (family names compare ASCII case-insensitively per CSS Fonts 3 §5.1), and
/// quote/whitespace-insensitive via <see cref="FontFamilyKey.Normalize"/> so a
/// face registered as <c>'TwitterChirp'</c> is found by <c>TwitterChirp</c>
/// and vice versa.
/// </remarks>
public sealed partial class FontFaceRegistry : IDisposable
{
    private readonly Dictionary<string, List<RegisteredFace>> _byFamily =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<CssFontFace, ScriptFace> _scriptFaces = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<CssFontFace> _blocking = new(ReferenceEqualityComparer.Instance);
    private readonly ConditionalWeakTable<byte[], StrongBox<DecodedFont?>> _decoded = new();
    private readonly HashSet<FontSpec> _requested = [];
    private readonly Lock _requestedLock = new();
    private readonly Lock _selectorLock = new();
    private FontSelector? _selector;
    private int _selectorVersion = -1;
    private FontFaceSet? _tracked;
    private Func<byte[], bool>? _accepts;
    private bool _disposed;

    /// <summary>Bumps when faces or fallback visibility change. Lets consumers that
    /// snapshot the registry (the cached text measurer, the paint backend's
    /// font collection) detect a new @font-face without re-parsing fonts on
    /// every use.</summary>
    public int Version { get; private set; }

    /// <summary>Preserves fallback metrics while hiding the ink of a loading face.</summary>
    public void BlockFallback(CssFontFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        if (_blocking.Add(face))
        {
            Version++;
        }
    }

    public void RevealFallback(CssFontFace face)
    {
        if (_blocking.Remove(face))
        {
            Version++;
        }
    }

    internal bool HasBlockingFaces => _blocking.Count > 0;

    internal bool BlocksInk(FontSpec spec, string? text)
    {
        if (_tracked is null)
        {
            return false;
        }

        HashSet<int>? points = null;
        if (text is not null)
        {
            points = [];
            foreach (var rune in text.EnumerateRunes())
            {
                points.Add(rune.Value);
            }
        }

        var faces = _tracked.Entries;
        var use = new FontUse(spec, points);
        var needed = FontFaceDemand.Needed(faces, static f => f.FamilyName, static f => f.UnicodeRanges, [use]);
        for (var i = 0; i < faces.Count; i++)
        {
            if (needed[i] && _blocking.Contains(faces[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Loads <paramref name="fontBytes"/> as a face and registers it with the
    /// descriptors of <paramref name="face"/>. Returns <c>false</c> if the
    /// font cannot be decoded; fail-soft to match the stylesheet/image
    /// fetchers.
    /// </summary>
    public bool TryAdd(WebFontFace face, ReadOnlySpan<byte> fontBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(face);
        ArgumentException.ThrowIfNullOrEmpty(face.Family);

        // Key on the canonical family name: surrounding quotes/whitespace are
        // CSS syntax, not part of the name, and must not split the key space.
        var family = FontFamilyKey.Normalize(face.Family);
        if (family.Length == 0 || fontBytes.Length == 0 || Decode(fontBytes) is not { } decoded)
        {
            return false;
        }

        Register(family, new RegisteredFace(face, decoded.Face(face), Owner: null));
        return true;
    }

    // The traits the font data declares, for the descriptors left auto.
    private static FontFaceTraits OwnTraits(byte[] font)
    {
        using var stream = new MemoryStream(font, writable: false);
        return SfntFaces.ReadTraits(stream) is [var first, ..] ? first : FontFaceTraits.Default;
    }

    // Registration is the boundary where bad src entries must fail so CSS
    // Fonts fallback can continue to the next source.
    private static DecodedFont? Decode(ReadOnlySpan<byte> fontBytes)
    {
        try
        {
            var decoded = Woff2Decoder.IsWoff2(fontBytes) ? Woff2Decoder.Decode(fontBytes) : fontBytes.ToArray();
            using var stream = new MemoryStream(decoded, writable: false);
            var loaded = new FontCollection().Add(stream);

            // Add reads only the name table. Force the glyph tables to load
            // here, or a font SixLabors cannot decode throws later, from
            // layout, where nothing can fall back to the next source.
            foreach (var style in loaded.GetAvailableStyles().Span)
            {
                if (!loaded.TryGetMetrics(style, out var metrics))
                {
                    return null;
                }

                _ = metrics.UnitsPerEm;
            }

            return new DecodedFont(loaded, OwnTraits(decoded));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Keeps the faces that script loaded into <paramref name="fonts"/>
    /// registered while they stay loaded and in the set (CSS Font Loading 3
    /// §3.4: the faces in the document's font source are the ones font
    /// matching uses). A face whose data does not decode is not registered.
    /// </summary>
    public void Track(FontFaceSet fonts)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(fonts);
        if (_tracked is not null)
        {
            throw new InvalidOperationException("The registry already tracks a font face set.");
        }

        _tracked = fonts;
        _accepts = CanDecode;
        fonts.AcceptsFontData = _accepts;
        fonts.FacesChanged += OnFacesChanged;
        SyncScriptFaces(fonts);
    }

    /// <summary>
    /// True when <paramref name="data"/> decodes the way registration decodes
    /// it, so layout and paint can draw with it. Safe to call from any thread.
    /// </summary>
    public bool CanDecode(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return FontData.IsFont(data) && Decoded(data) is not null;
    }

    private DecodedFont? Decoded(byte[] data) =>
        _decoded.GetValue(data, static d => new StrongBox<DecodedFont?>(Decode(d))).Value;

    /// <summary>Records a font request that text layout made. Safe to call
    /// from any thread.</summary>
    internal void NoteRequested(FontSpec spec)
    {
        lock (_requestedLock)
        {
            _requested.Add(spec);
        }
    }

    /// <summary>How many distinct font requests text layout has made. Safe to
    /// call from any thread.</summary>
    public int RequestedCount
    {
        get
        {
            lock (_requestedLock)
            {
                return _requested.Count;
            }
        }
    }

    /// <summary>The font requests text layout made since this registry was
    /// created. Safe to call from any thread.</summary>
    public IReadOnlyList<FontSpec> RequestedFonts()
    {
        lock (_requestedLock)
        {
            return [.. _requested];
        }
    }

    /// <summary>True when <paramref name="family"/> names an installed font
    /// family or a CSS generic family.</summary>
    public static bool IsInstalledFamily(string family)
    {
        ArgumentNullException.ThrowIfNull(family);
        var name = FontFamilyKey.Normalize(family);
        if (InstalledFonts.TryGetFaces(name, out _))
        {
            return true;
        }

        foreach (var substitute in ImageSharpFontLookup.ExpandGeneric(name))
        {
            if (InstalledFonts.TryGetFaces(substitute, out _))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The font selector over the faces registered now.</summary>
    internal FontSelector Selector
    {
        get
        {
            lock (_selectorLock)
            {
                if (_selector is null || _selectorVersion != Version)
                {
                    _selector = new FontSelector(this, SnapshotFaces());
                    _selectorVersion = Version;
                }

                return _selector;
            }
        }
    }

    private Dictionary<string, FontFaceHandle[]> SnapshotFaces()
    {
        var faces = new Dictionary<string, FontFaceHandle[]>(StringComparer.OrdinalIgnoreCase);
        if (_disposed)
        {
            return faces;
        }

        foreach (var (family, registered) in _byFamily)
        {
            var handles = new FontFaceHandle[registered.Count];
            for (var i = 0; i < registered.Count; i++)
            {
                handles[i] = registered[i].Data.Handle;
            }

            faces[family] = handles;
        }

        return faces;
    }

    private void OnFacesChanged(FontFaceSet fonts)
    {
        if (!_disposed)
        {
            SyncScriptFaces(fonts);
        }
    }

    private void SyncScriptFaces(FontFaceSet fonts)
    {
        var wanted = new Dictionary<CssFontFace, ScriptFace>(ReferenceEqualityComparer.Instance);
        foreach (var face in fonts.ScriptLoadedFaces())
        {
            var family = FontFamilyKey.Normalize(face.FamilyName);
            if (family.Length == 0 || face.Data is not { } data)
            {
                continue;
            }

            if (Decoded(data) is not { } decoded)
            {
                continue;
            }

            var descriptors = new WebFontFace(family, DeclaredFontFaceTraits.Of(face.Traits), face.UnicodeRange.Length == 0 ? null : face.UnicodeRanges, FontFaceParser.ParseDisplay(face.Display))
            {
                Settings = FontFaceSettings.From(face),
            };
            wanted[face] = _scriptFaces.TryGetValue(face, out var current)
                && current.Face.Descriptors == descriptors
                && current.Face.Data is FetchedFont currentFont
                && ReferenceEquals(currentFont.Source, decoded)
                ? current
                : new ScriptFace(family, new RegisteredFace(descriptors, decoded.Face(descriptors), face));
        }

        var changed = false;
        foreach (var (face, registered) in _scriptFaces.ToArray())
        {
            if (!wanted.TryGetValue(face, out var next) || !ReferenceEquals(next, registered))
            {
                Unregister(registered);
                _scriptFaces.Remove(face);
                changed = true;
            }
        }

        foreach (var (face, next) in wanted)
        {
            if (!_scriptFaces.ContainsKey(face))
            {
                Register(next.Family, next.Face);
                _scriptFaces[face] = next;
                changed = true;
            }
        }

        if (changed)
        {
            Version++;
        }
    }

    private void Unregister(ScriptFace registered)
    {
        if (_byFamily.TryGetValue(registered.Family, out var faces))
        {
            faces.RemoveAll(f => ReferenceEquals(f.Owner, registered.Face.Owner));
            if (faces.Count == 0)
            {
                _byFamily.Remove(registered.Family);
            }
        }
    }

    private sealed record ScriptFace(string Family, RegisteredFace Face);

    // Font matching uses the same family that passed source validation.
    private sealed record DecodedFont(FontFamily Family, FontFaceTraits Traits)
    {
        public FetchedFont Face(WebFontFace descriptors) => new(this,
            FontFaceHandle.FromFamily(descriptors.Traits.Resolve(Traits), descriptors.UnicodeRange, Family, descriptors.Settings));
    }

    /// <summary>
    /// Registers the installed font face that <c>local(<paramref name="faceName"/>)</c>
    /// names with the descriptors of <paramref name="face"/>. Per CSS Fonts 4
    /// §4.3.3.1 the name matches one face by its full font name or PostScript
    /// name, never a family. Returns <c>false</c> when no installed face has
    /// that name. Faces inside font collection files (<c>.ttc</c>,
    /// <c>.otc</c>) are not matched.
    /// </summary>
    public bool TryAddLocal(WebFontFace face, string faceName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(face);
        ArgumentException.ThrowIfNullOrEmpty(face.Family);
        var family = FontFamilyKey.Normalize(face.Family);
        if (family.Length == 0 || !s_installedFaces.Value.TryGetValue(faceName.Trim(), out var path))
        {
            return false;
        }

        var traits = face.Traits.Resolve(OwnTraits(File.ReadAllBytes(path)));
        var handle = FontFaceHandle.FromFile(traits, face.UnicodeRange, path, face.Settings);
        Register(family, new RegisteredFace(face, new InstalledFont(path, handle), Owner: null));
        return true;
    }

    private void Register(string family, RegisteredFace face)
    {
        if (!_byFamily.TryGetValue(family, out var faces))
        {
            faces = [];
            _byFamily[family] = faces;
        }

        faces.Add(face);
        Version++;
    }

    // Full font name and PostScript name of each installed single-face font
    // file, mapped to its path. Built on the first local() lookup.
    private static readonly Lazy<FrozenDictionary<string, string>> s_installedFaces = new(IndexInstalledFaces);

    private static FrozenDictionary<string, string> IndexInstalledFaces()
    {
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var family in SystemFonts.Families)
            {
                if (!family.TryGetPaths(out var paths))
                {
                    continue;
                }

                foreach (var path in paths.Span)
                {
                    IndexInstalledFace(path, byName);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // No readable system fonts: every local() lookup misses.
        }

        return byName.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static void IndexInstalledFace(string path, Dictionary<string, string> byName)
    {
        if (path.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".otc", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var description = FontDescription.LoadDescription(path);
            byName.TryAdd(description.FontNameInvariantCulture, path);
            byName.TryAdd(description.GetNameById(CultureInfo.InvariantCulture, KnownNameIds.PostscriptName), path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An unreadable font file is not a local() candidate.
        }
    }

    /// <summary>
    /// Disposes the registry; subsequent registrations throw and no registered
    /// faces are exposed to paint backends.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_tracked is not null)
        {
            _tracked.FacesChanged -= OnFacesChanged;
            if (ReferenceEquals(_tracked.AcceptsFontData, _accepts))
            {
                _tracked.AcceptsFontData = static data => FontData.IsFont(data);
            }

            _tracked = null;
        }

        _byFamily.Clear();
        _scriptFaces.Clear();
        _blocking.Clear();
        Version++;
    }

    /// <summary>Where a registered face's data comes from, with the face
    /// handle font matching draws it through.</summary>
    private abstract record FaceData(FontFaceHandle Handle);

    /// <summary>The decoded family of a fetched <c>url()</c> source.</summary>
    private sealed record FetchedFont(DecodedFont Source, FontFaceHandle Handle) : FaceData(Handle);

    /// <summary>The file of the installed face a <c>local()</c> source matched.</summary>
    private sealed record InstalledFont(string Path, FontFaceHandle Handle) : FaceData(Handle);

    /// <summary><paramref name="Owner"/> is the script <c>FontFace</c> the
    /// face came from, or null for an <c>@font-face</c> rule's face.</summary>
    private sealed record RegisteredFace(WebFontFace Descriptors, FaceData Data, CssFontFace? Owner);
}
