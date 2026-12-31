// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Image;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Dom;

/// <summary>A fetched and decoded image.</summary>
/// <param name="Image">The raster or vector image. The host that fetched it owns it.</param>
/// <param name="Density">The pixel density of the selected source.</param>
/// <param name="CorsSameOrigin">False when the response was opaque, which makes
/// a canvas that draws the image unreadable.</param>
public sealed record LoadedImage(ImageSource Image, double Density, bool CorsSameOrigin)
{
    /// <summary>The density-corrected natural dimensions in CSS pixels.</summary>
    public NaturalSize Natural => Image.Natural is var n
        ? NaturalSize.Partial(n.Width / Density, n.Height / Density, n.Ratio)
        : default;

    /// <summary>The density-corrected natural width in CSS pixels. An image
    /// without one reports its width in the 300 x 150 default object size.</summary>
    public double NaturalWidth => Natural.Concrete(300, 150).Width;

    /// <summary>The density-corrected natural height in CSS pixels, or the
    /// height in the 300 x 150 default object size.</summary>
    public double NaturalHeight => Natural.Concrete(300, 150).Height;
}

/// <summary>The state of an image request (HTML §4.8.4.3.1). This engine
/// buffers whole responses, so a request is never partially available.</summary>
public abstract record ImageRequestState
{
    private ImageRequestState()
    {
    }

    /// <summary>No image data yet: the fetch is in flight, deferred or not started.</summary>
    public sealed record Unavailable : ImageRequestState;

    /// <summary>The image is fetched and decoded.</summary>
    /// <param name="Image">The decoded image.</param>
    public sealed record Available(LoadedImage Image) : ImageRequestState;

    /// <summary>The image failed to fetch or decode, or no source was selected.</summary>
    public sealed record Broken : ImageRequestState;
}

/// <summary>One image request of an <c>&lt;img&gt;</c>: its current URL and state.</summary>
public sealed class ImageRequest
{
    internal ImageRequest(Element element, string currentUrl, ImageRequestState state)
    {
        Element = element;
        CurrentUrl = currentUrl;
        State = state;
    }

    public Element Element { get; }

    /// <summary>The URL the request fetches, or the empty string.</summary>
    public string CurrentUrl { get; internal set; }

    public ImageRequestState State { get; internal set; }

    // Started by "react to environment changes": failure keeps the current request.
    internal bool ForEnvironment { get; init; }
}

/// <summary>The state of a CORS settings attribute such as <c>crossorigin</c>.</summary>
public enum ImageCorsMode
{
    /// <summary>The attribute is absent: a no-cors request.</summary>
    NoCors,

    Anonymous,

    UseCredentials,
}

/// <summary>An image source picked from <c>srcset</c>, <c>sizes</c>,
/// <c>&lt;picture&gt;</c> or <c>src</c>.</summary>
/// <param name="Url">The URL as written, not yet parsed.</param>
/// <param name="Density">Its pixel density.</param>
public sealed record ImageSourceSelection(string Url, double Density);

/// <summary>What the page host supplies to "update the image data".</summary>
/// <param name="SelectSource">"Select an image source": the source for the
/// element in the current environment, or null when there is none.</param>
/// <param name="ResolveUrl">Parses a URL against the document's base URL, or
/// gives null when it does not parse.</param>
public sealed record ImageEnvironment(
    Func<Element, ImageSourceSelection?> SelectSource,
    Func<string, StarlingUrl?> ResolveUrl);

/// <summary>What the host does after "update the image data" ran.</summary>
public abstract record ImageUpdate
{
    private ImageUpdate()
    {
    }

    /// <summary>Nothing to fetch and no event.</summary>
    public sealed record None : ImageUpdate;

    /// <summary>Fire <c>error</c> at the element, as a task.</summary>
    public sealed record FireError : ImageUpdate;

    /// <summary>Fetch <paramref name="Url"/> for <paramref name="Request"/>, then
    /// call <see cref="HtmlImageElements.Finish"/>.</summary>
    /// <param name="Request">The request the response completes.</param>
    /// <param name="Url">The parsed URL.</param>
    /// <param name="Cors">The <c>crossorigin</c> state.</param>
    /// <param name="Density">The density of the selected source.</param>
    public sealed record Fetch(ImageRequest Request, StarlingUrl Url, ImageCorsMode Cors, double Density) : ImageUpdate;
}

/// <summary>
/// HTML §4.8.4.3.4 "update the image data" and the members of
/// <c>HTMLImageElement</c> that read its image requests. A page host attaches
/// a scheduler to its document. Relevant mutations then ask the host to run
/// <see cref="RunUpdate"/> once the current script yields, and the host fetches
/// and calls <see cref="Finish"/>. Elements of a document without a host keep
/// no requests.
/// </summary>
public static class HtmlImageElements
{
    private static readonly ConditionalWeakTable<Element, ImageState> States = [];
    private sealed record Scheduler(Action<Element> Schedule, Action<Element>? Removed, Func<string?, string?, bool>? SameReferrerPolicy);
    private static readonly ConditionalWeakTable<Document, Scheduler> Schedulers = [];
    private static readonly ConditionalWeakTable<Document, AutoSizeUpdates> AutoSizes = [];

    // A document with ResizeObservers applies automatic source size changes
    // after broadcasting the page's active observations for that frame.
    internal sealed class AutoSizeUpdates
    {
        internal Action? Pending { get; set; }

        internal bool Run()
        {
            var refresh = Pending;
            Pending = null;
            refresh?.Invoke();
            return refresh is not null;
        }
    }

    internal static AutoSizeUpdates ObserveAutoSizes(Document document)
        => AutoSizes.GetValue(document, static _ => new AutoSizeUpdates());

    internal static void RefreshAfterResize(Document document, Action refresh)
    {
        if (AutoSizes.TryGetValue(document, out var updates))
        {
            updates.Pending = refresh;
        }
        else
        {
            refresh();
        }
    }

    private sealed class ImageState(Element element)
    {
        public ImageRequest Current { get; set; } = new(element, "", new ImageRequestState.Unavailable());

        public ImageRequest? Pending { get; set; }

        // Advances on each relevant mutation. RunUpdate handles the latest one.
        public int Generation { get; set; }

        public int RanGeneration { get; set; }

        // The element's last selected source and its pixel density.
        public ImageSourceSelection? LastSelected { get; set; }

        public List<(int Generation, Action<bool> Settle)>? DecodeWaiters { get; set; }
    }

    /// <summary>Installs the host that runs updates for elements of
    /// <paramref name="document"/>, or removes it when <paramref name="scheduler"/> is null.</summary>
    public static void Attach(Document document, Action<Element>? scheduler)
        => Attach(document, scheduler, null);

    internal static void Attach(Document document, Action<Element>? scheduler, Action<Element>? removed,
        Func<string?, string?, bool>? sameReferrerPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (scheduler is null)
        {
            Schedulers.Remove(document);
            if (AutoSizes.TryGetValue(document, out var updates))
            {
                updates.Pending = null;
            }
            AutoSizes.Remove(document);
        }
        else
        {
            Schedulers.AddOrUpdate(document, new Scheduler(scheduler, removed, sameReferrerPolicy));
        }
    }

    public static bool IsImage(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.LocalName == "img" && element.Namespace == Element.HtmlNamespace;
    }

    internal static bool IsImageButton(Element element) =>
        element is { LocalName: "input", Namespace: Element.HtmlNamespace } && HtmlInputTypes.TypeOf(element) == "image";

    internal static LiveElementCollection SourcesIn(Document document)
        => new(document, static element => IsImage(element) || IsImageButton(element));

    private static bool IsLoadableImage(Element element) => element is Svg.SvgImageElement || IsImage(element) || IsImageButton(element);

    /// <summary>Marks a relevant mutation of <paramref name="image"/> and asks
    /// its document's host to run the update.</summary>
    public static void RequestUpdate(Element image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!IsLoadableImage(image) || image.OwnerDocument is not { } document || !Schedulers.TryGetValue(document, out var scheduler))
        {
            return;
        }

        States.GetValue(image, static e => new ImageState(e)).Generation++;
        scheduler.Schedule(image);
    }

    /// <summary>The steps of "update the image data" after its microtask: picks
    /// the source, updates the requests and says what the host must do.</summary>
    public static ImageUpdate RunUpdate(Element image, ImageEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(environment);
        if (!IsLoadableImage(image))
        {
            // The input can leave the Image Button state before its queued update.
            return new ImageUpdate.None();
        }

        var state = States.GetValue(image, static e => new ImageState(e));
        if (state.RanGeneration == state.Generation && state.Generation != 0)
        {
            return new ImageUpdate.None();
        }

        state.RanGeneration = state.Generation;
        if (environment.SelectSource(image) is not { } selected)
        {
            // Step 11: no source breaks the current request.
            state.Pending = null;
            ReplaceCurrent(state, new ImageRequest(image, "", new ImageRequestState.Broken()));
            return image.HasAttribute("src") || UsesSrcsetOrPicture(image) ? new ImageUpdate.FireError() : new ImageUpdate.None();
        }

        if (environment.ResolveUrl(selected.Url) is not { } url)
        {
            state.Pending = null;
            ReplaceCurrent(state, new ImageRequest(image, selected.Url, new ImageRequestState.Broken()));
            return new ImageUpdate.FireError();
        }

        var urlString = url.ToString();
        if (state.Pending is { } pending && pending.CurrentUrl == urlString)
        {
            return new ImageUpdate.None();
        }

        // Step 14 for a request whose fetch is still running.
        if (state.Current.CurrentUrl == urlString && state.Current.State is ImageRequestState.Unavailable)
        {
            state.Pending = null;
            return new ImageUpdate.None();
        }

        state.LastSelected = selected;
        var request = new ImageRequest(image, urlString, new ImageRequestState.Unavailable());
        if (state.Current.State is ImageRequestState.Unavailable or ImageRequestState.Broken)
        {
            state.Pending = null;
            ReplaceCurrent(state, request);
        }
        else
        {
            state.Pending = request;
        }

        return new ImageUpdate.Fetch(request, url, CorsMode(image), selected.Density);
    }

    /// <summary>Completes <paramref name="request"/> with its decoded image, or
    /// with null when the fetch or decode failed. Returns the event to fire at
    /// the element, or null when the request was replaced meanwhile.</summary>
    public static string? Finish(ImageRequest request, LoadedImage? loaded)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!States.TryGetValue(request.Element, out var state)
            || (!ReferenceEquals(state.Current, request) && !ReferenceEquals(state.Pending, request)))
        {
            return null;
        }

        if (request.ForEnvironment)
        {
            // HTML §4.8.4.3.6: a failed fetch leaves the current request as it is.
            state.Pending = null;
            if (loaded is null)
            {
                return null;
            }

            state.Current = request;
            request.State = new ImageRequestState.Available(loaded);
            SettleWaiters(state, decoded: true, beforeGeneration: int.MaxValue);
            return "load";
        }

        // A pending request becomes the current one either way: HTML aborts
        // the old current request when the new one fails, too.
        state.Current = request;
        state.Pending = null;
        if (loaded is null)
        {
            request.State = new ImageRequestState.Broken();
            SettleWaiters(state, decoded: false, beforeGeneration: int.MaxValue);
            return "error";
        }

        request.State = new ImageRequestState.Available(loaded);
        SettleWaiters(state, decoded: true, beforeGeneration: int.MaxValue);
        return "load";
    }

    /// <summary>
    /// HTML §4.8.4.3.6 "react to environment changes", after the viewport or
    /// device scale changed: when another source of <c>srcset</c> or
    /// <c>&lt;picture&gt;</c> now fits, starts a pending request for it. The
    /// current image stays until that request loads.
    /// </summary>
    public static ImageUpdate ReactToEnvironmentChange(Element image, ImageEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(environment);
        // An image still fetching its current request, or waiting to load lazily, keeps it.
        if (!IsImage(image) || !UsesSrcsetOrPicture(image) || !States.TryGetValue(image, out var state)
            || state.Pending is not null || state.Current.State is ImageRequestState.Unavailable || image.OwnerDocument is not { } document || !Schedulers.TryGetValue(document, out _)
            || environment.SelectSource(image) is not { } selected || selected == state.LastSelected
            || environment.ResolveUrl(selected.Url) is not { } url)
        {
            return new ImageUpdate.None();
        }

        state.LastSelected = selected;
        var request = new ImageRequest(image, url.ToString(), new ImageRequestState.Unavailable()) { ForEnvironment = true };
        state.Pending = request;
        return new ImageUpdate.Fetch(request, url, CorsMode(image), selected.Density);
    }

    /// <summary>True when the request is still the element's current or pending request.</summary>
    public static bool IsActive(ImageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return States.TryGetValue(request.Element, out var state)
            && (ReferenceEquals(state.Current, request) || ReferenceEquals(state.Pending, request));
    }

    /// <summary>The image of the current request, or null when it is not available.</summary>
    public static LoadedImage? CurrentImage(Element image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return States.TryGetValue(image, out var state) && state.Current.State is ImageRequestState.Available { Image: var loaded }
            ? loaded
            : null;
    }

    /// <summary>True when the element has requests: its document had a host
    /// when one of its relevant mutations happened.</summary>
    public static bool HasRequests(Element image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return States.TryGetValue(image, out _);
    }

    // Source selection runs in a microtask. A canvas must not capture
    // the previous pixels between a mutation and that selection.
    internal static bool IsSelectingSource(Element image) =>
        States.TryGetValue(image, out var state) && state.Generation != state.RanGeneration;

    internal static int UpdateGeneration(Element image) =>
        States.TryGetValue(image, out var state) ? state.Generation : 0;

    /// <summary>True when the current request is broken and none is pending.</summary>
    public static bool IsBroken(Element image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return States.TryGetValue(image, out var state) && state.Pending is null && state.Current.State is ImageRequestState.Broken;
    }

    /// <summary>The <c>complete</c> getter (HTML §4.8.4.3).</summary>
    public static bool IsComplete(Element image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var src = image.GetAttribute("src");
        var hasSrcset = image.HasAttribute("srcset");
        if ((src is null && !hasSrcset) || (!hasSrcset && src == ""))
        {
            return true;
        }

        return States.TryGetValue(image, out var state)
            && state.Pending is null
            && state.RanGeneration == state.Generation
            && state.Current.State is ImageRequestState.Available or ImageRequestState.Broken;
    }

    /// <summary>The density-corrected natural width, or 0 when no image is available.</summary>
    public static uint NaturalWidth(Element image) =>
        CurrentImage(image) is { } loaded ? (uint)Math.Min(loaded.NaturalWidth, uint.MaxValue) : 0;

    /// <summary>The density-corrected natural height, or 0 when no image is available.</summary>
    public static uint NaturalHeight(Element image) =>
        CurrentImage(image) is { } loaded ? (uint)Math.Min(loaded.NaturalHeight, uint.MaxValue) : 0;

    /// <summary>The <c>currentSrc</c> getter: the current request's URL.</summary>
    public static string CurrentSrc(Element image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return States.TryGetValue(image, out var state) ? state.Current.CurrentUrl : "";
    }

    /// <summary>
    /// HTML §4.8.4.3 <c>decode()</c>: calls <paramref name="settle"/> with true
    /// once the current request is available, or with false when it breaks or a
    /// later update replaces it. Settles at once when the outcome is known.
    /// </summary>
    public static void WhenDecoded(Element image, Action<bool> settle)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(settle);
        if (image.OwnerDocument is not { } document || !Schedulers.TryGetValue(document, out _))
        {
            settle(false);
            return;
        }

        var state = States.GetValue(image, static e => new ImageState(e));
        if (state.Pending is null && state.RanGeneration == state.Generation)
        {
            switch (state.Current.State)
            {
                case ImageRequestState.Available:
                    settle(true);
                    return;
                case ImageRequestState.Broken:
                    settle(false);
                    return;
            }

            if (state.Current.CurrentUrl.Length == 0)
            {
                settle(false);
                return;
            }
        }

        (state.DecodeWaiters ??= []).Add((state.Generation, settle));
    }

    /// <summary>HTML §4.8.4.3.6: a change to an attribute of an image or of a
    /// <c>source</c> in a <c>picture</c> is a relevant mutation.</summary>
    internal static void AttributeChanged(Element element, string name, string? oldValue)
    {
        if (element.Namespace != Element.HtmlNamespace)
        {
            return;
        }

        switch (element.LocalName, name)
        {
            case ("input", "type") when !IsImageButton(element):
                States.Remove(element);
                break;
            case ("input", "src" or "type"):
            case ("img", "src" or "srcset" or "sizes"):
                RequestUpdate(element);
                break;
            case ("img", "crossorigin"):
                if (CorsMode(element) != ParseCorsMode(oldValue))
                {
                    RequestUpdate(element);
                }
                break;
            case ("img", "referrerpolicy"):
                if (element.OwnerDocument is { } document && Schedulers.TryGetValue(document, out var scheduler)
                    && scheduler.SameReferrerPolicy?.Invoke(oldValue, element.GetAttribute(name)) != true)
                {
                    RequestUpdate(element);
                }
                break;
            case ("source", "srcset" or "sizes" or "media" or "type" or "width" or "height")
                when element.ParentNode is Element { LocalName: "picture", Namespace: Element.HtmlNamespace }:
                UpdatePictureImages(element.NextSibling);
                break;
        }
    }

    // A request and its environment belong to the document that started it.
    // The adopting steps also run for images in detached subtrees.
    internal static void Adopted(Element element)
    {
        if (!IsLoadableImage(element))
        {
            return;
        }
        if (States.Remove(element, out var old))
        {
            SettleWaiters(old, decoded: false, beforeGeneration: int.MaxValue);
        }
        RequestUpdate(element);
    }

    /// <summary>HTML insertion and removing steps for images and sources.</summary>
    internal static void ChildrenChanged(Node parent, Node child)
    {
        if ((parent.OwnerDocument ?? parent as Document) is { } document && Schedulers.TryGetValue(document, out var scheduler))
        {
            if (child.ParentNode == parent)
            {
                // Markup and clones set their attributes without a mutation, so an
                // image that arrives with them has not run "update the image data" yet.
                StartNewImages(child);
            }
            else if (child is Element root)
            {
                scheduler.Removed?.Invoke(root);
            }
        }

        if (parent is not Element { LocalName: "picture", Namespace: Element.HtmlNamespace } picture)
        {
            return;
        }

        if (child is Element { LocalName: "source", Namespace: Element.HtmlNamespace })
        {
            // Inserting or removing a source affects every image, whereas
            // changing its attributes affects only following images.
            UpdatePictureImages(picture.FirstChild);
        }
        else if (child is Element image && IsImage(image))
        {
            RequestUpdate(image);
        }
    }

    /// <summary>A cloned image's attributes are set, which is a relevant mutation.</summary>
    internal static void Cloned(Element clone)
    {
        if ((IsImage(clone) || IsImageButton(clone)) && !States.TryGetValue(clone, out _))
        {
            RequestUpdate(clone);
        }
    }

    private static void StartNewImages(Node root)
    {
        if (root is not Element element)
        {
            return;
        }

        if (IsLoadableImage(element) && !States.TryGetValue(element, out _))
        {
            RequestUpdate(element);
        }

        foreach (var node in element.Descendants())
        {
            if (node is Element image && IsLoadableImage(image) && !States.TryGetValue(image, out _))
            {
                RequestUpdate(image);
            }
        }
    }

    private static void UpdatePictureImages(Node? first)
    {
        for (var child = first; child is not null; child = child.NextSibling)
        {
            if (child is Element element && IsImage(element))
            {
                RequestUpdate(element);
            }
        }
    }

    internal static bool UsesSrcsetOrPicture(Element image) =>
        image.HasAttribute("srcset") || image.ParentNode is Element { LocalName: "picture", Namespace: Element.HtmlNamespace };

    private static void ReplaceCurrent(ImageState state, ImageRequest request)
    {
        state.Current = request;
        // A decode() called before this update waits for the request it makes.
        SettleWaiters(state, decoded: false, beforeGeneration: state.Generation);
        if (request.State is ImageRequestState.Broken)
        {
            SettleWaiters(state, decoded: false, beforeGeneration: int.MaxValue);
        }
    }

    private static void SettleWaiters(ImageState state, bool decoded, int beforeGeneration)
    {
        if (state.DecodeWaiters is not { Count: > 0 } waiters)
        {
            return;
        }

        var settled = waiters.FindAll(w => w.Generation < beforeGeneration || beforeGeneration == int.MaxValue);
        waiters.RemoveAll(w => w.Generation < beforeGeneration || beforeGeneration == int.MaxValue);
        foreach (var (_, settle) in settled)
        {
            settle(decoded);
        }
    }

    /// <summary>The request mode of <paramref name="image"/>'s <c>crossorigin</c> attribute, a CORS settings
    /// attribute (HTML §2.5.4): no attribute is no-cors, and an invalid value is Anonymous.</summary>
    public static ImageCorsMode CorsMode(Element image) =>
        ParseCorsMode((image ?? throw new ArgumentNullException(nameof(image))).GetAttribute("crossorigin"));

    private static ImageCorsMode ParseCorsMode(string? raw) => raw switch
    {
        null => ImageCorsMode.NoCors,
        var value when value.Equals("use-credentials", StringComparison.OrdinalIgnoreCase) => ImageCorsMode.UseCredentials,
        _ => ImageCorsMode.Anonymous,
    };
}

/// <summary>The <c>HTMLImageElement</c> members that the generated bindings call.</summary>
public static class HtmlImageElementMembers
{
    extension(Element element)
    {
        public uint ImageNaturalWidth => HtmlImageElements.NaturalWidth(element);

        public uint ImageNaturalHeight => HtmlImageElements.NaturalHeight(element);

        public bool ImageComplete => HtmlImageElements.IsComplete(element);

        public string ImageCurrentSrc => HtmlImageElements.CurrentSrc(element);
    }
}
