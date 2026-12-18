// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Bindings.Streams;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Runtime;
using Starling.Net;

namespace Starling.Bindings;

/// <summary>
/// Installs the File API in windows and workers, plus drag data and the
/// Clipboard API in windows. Blob URLs go into the session's
/// <see cref="BlobUrlStore"/>, where every resource loader of the session
/// resolves them, and are revoked when the page's script session ends.
/// </summary>
public static class FileApiBinding
{
    private sealed record FileContext(BlobUrlStore Store, Func<Url.Origin> Origin, Action<Action> Post);

    private static readonly ConditionalWeakTable<JsRealm, FileContext> Stores = [];

    /// <summary>Binds the interfaces in <paramref name="runtime"/>'s realm.
    /// <paramref name="blobUrls"/> is the session's store, or null for a realm
    /// that no loader serves.</summary>
    public static void Install(JsRuntime runtime, BlobUrlStore? blobUrls)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var realm = runtime.Realm;
        if (Stores.TryGetValue(realm, out _))
        {
            return;
        }

        Stores.Add(realm, new FileContext(blobUrls ?? new BlobUrlStore(),
            () => EnvironmentOrigins.Of(realm, WindowBinding.AssociatedDocument(realm)), task => QueueTask(realm, task)));
        FileApiBindings.Install(realm);
        IdlInterfaces.RegisterWrapper<WindowClipboard>(realm, (prototype, clipboard) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, clipboard);
            EventTargetBinding.BindWrapper(wrapper, clipboard);
            return wrapper;
        });
        BindReader(realm);
    }

    internal static void InstallWorker(JsRealm realm, BlobUrlStore blobUrls, Url.Origin origin, Action<Action> post)
    {
        Stores.AddOrUpdate(realm, new FileContext(blobUrls, () => origin, post));
        FileApiBindings.InstallWorker(realm);
        BindReader(realm);
    }

    private static void BindReader(JsRealm realm)
    {
        IdlInterfaces.RegisterWrapper<WebFileReader>(realm, (prototype, reader) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, reader);
            EventTargetBinding.BindWrapper(wrapper, new InMemoryEventTarget());
            return wrapper;
        });
        Generated.DeclarativeMembersGenerated.Install(realm, "FileReader");
    }

    /// <summary>Revokes every blob URL that scripts of <paramref name="runtime"/> created.</summary>
    public static void Shutdown(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (Stores.TryGetValue(runtime.Realm, out var urls))
        {
            urls.Store.RevokeAll(runtime.Realm);
        }
    }

    internal static string CreateObjectUrl(JsRealm realm, WebBlob blob)
    {
        var urls = Context(realm);
        return urls.Store.Add(blob, urls.Origin(), realm);
    }

    internal static string CreateObjectUrl(JsRealm realm, Dom.Media.MediaSource source)
    {
        var urls = Context(realm);
        return urls.Store.AddMediaSource(source, urls.Origin(), realm);
    }

    internal static void RevokeObjectUrl(JsRealm realm, string url)
    {
        var urls = Context(realm);
        urls.Store.Revoke(url, urls.Origin());
    }

    /// <summary>The entry of a <c>blob:</c> URL that a page of this realm's
    /// origin may fetch, resolved now as the URL parser does; null otherwise.</summary>
    internal static BlobUrlEntry? ResolveSameOrigin(JsRealm realm, Url.Url url)
    {
        if (!Stores.TryGetValue(realm, out var urls) || urls.Store.Resolve(url) is not { } entry)
        {
            return null;
        }

        return entry.Origin == urls.Origin() ? entry : null;
    }

    /// <summary>The entry of a <c>blob:</c> URL from any origin, resolved now
    /// as the URL parser does; null when the store has none.</summary>
    internal static BlobUrlEntry? Resolve(JsRealm realm, Url.Url url) =>
        Stores.TryGetValue(realm, out var urls) ? urls.Store.Resolve(url) : null;

    /// <summary>Resolves the blob URL entry of a page's request when the URL
    /// is parsed, as Fetch requires. Returns the request unchanged for other
    /// schemes, and null when a <c>blob:</c> URL gives a network error.</summary>
    internal static Net.Http.HttpRequest? WithBlobUrlEntry(JsRealm realm, Net.Http.HttpRequest request)
    {
        if (!request.Url.IsBlob)
        {
            return request;
        }

        return ResolveSameOrigin(realm, request.Url) is { } entry ? request.WithBlobUrlEntry(entry) : null;
    }

    internal static Action<Action> ReadTasks(JsRealm realm) => Context(realm).Post;

    // A standalone realm has an opaque origin and a store of its own.
    private static FileContext Context(JsRealm realm) =>
        Stores.GetValue(realm, static owner =>
        {
            var origin = Url.Origin.NewOpaque();
            return new FileContext(new BlobUrlStore(), () => origin, task => QueueTask(owner, task));
        });

    /// <summary>Queue a task on the session's loop, or run it now when no
    /// session pumps the realm.</summary>
    internal static void QueueTask(JsRealm realm, Action task)
    {
        if (!MessagingBinding.TryQueueTask(realm, task))
        {
            ErrorReporting.RunWithVm(realm, task);
        }
    }
}

internal static partial class WebUrlBindings
{
    private static partial JsValue URLStaticCreateObjectURL(JsRealm realm, JsValue[] args)
    {
        if (IdlInterfaces.Unwrap<Dom.Media.MediaSource>(args[0]) is { } source)
        {
            return JsValue.String(FileApiBinding.CreateObjectUrl(realm, source));
        }

        var blob = IdlMarshal.ToInterface<WebBlob>(realm, args[0], "Blob");
        return JsValue.String(FileApiBinding.CreateObjectUrl(realm, blob));
    }

    private static partial JsValue URLStaticRevokeObjectURL(JsRealm realm, string url)
    {
        FileApiBinding.RevokeObjectUrl(realm, url);
        return JsValue.Undefined;
    }
}

/// <summary>The implementation of a script's <c>ClipboardItem</c>: script
/// promises from its constructor, or blobs read from the clipboard.</summary>
internal sealed class ScriptClipboardItem
{
    private ScriptClipboardItem(IReadOnlyList<(ClipboardFormat Format, ClipboardItemData Data)> representations,
        PresentationStyle presentationStyle, ClipboardSnapshot? source)
    {
        Representations = representations;
        PresentationStyle = presentationStyle;
        Source = source;
    }

    public IReadOnlyList<(ClipboardFormat Format, ClipboardItemData Data)> Representations { get; }

    public PresentationStyle PresentationStyle { get; }

    /// <summary>The clipboard and change count an item from <c>read()</c> came from.</summary>
    public ClipboardSnapshot? Source { get; }

    /// <summary>The cached <c>types</c> FrozenArray.</summary>
    public JsValue? TypesArray { get; set; }

    public static ScriptClipboardItem FromScript(IReadOnlyList<(ClipboardFormat, ClipboardItemData)> representations, PresentationStyle style) =>
        new(representations, style, null);

    public static ScriptClipboardItem FromClipboard(ClipboardEntry entry, ClipboardSnapshot source) =>
        new([.. entry.Representations.Select(r => (r.Format, (ClipboardItemData)new ClipboardItemData.Stored(r.Data)))], entry.PresentationStyle, source);
}

internal sealed record ClipboardSnapshot(SessionClipboard Store, long ChangeCount);

/// <summary>The data of one representation of a <see cref="ScriptClipboardItem"/>.</summary>
internal abstract record ClipboardItemData
{
    private ClipboardItemData()
    {
    }

    public sealed record Script(JsPromise Promise) : ClipboardItemData;

    public sealed record Stored(WebBlob Blob) : ClipboardItemData;
}

internal static partial class FileApiBindings
{
    // The generated group also installs window-only drag, clipboard and input interfaces.
    internal static void InstallWorker(JsRealm realm) => InstallFileReader(realm);

    private sealed class TypesCache(int version, JsValue array)
    {
        public int Version { get; } = version;
        public JsValue Array { get; } = array;
    }

    private static readonly ConditionalWeakTable<DataTransfer, TypesCache> DataTransferTypesCache = [];

    // HTML: the same FrozenArray until the drag data store item list changes.
    private static partial JsValue DataTransferTypes(JsRealm realm, DataTransfer self, JsObject wrapper)
    {
        if (DataTransferTypesCache.TryGetValue(self, out var cached) && cached.Version == self.Version)
        {
            return cached.Array;
        }

        var array = IdlMarshal.FrozenArray(realm, [.. self.Types.Select(JsValue.String)]);
        DataTransferTypesCache.AddOrUpdate(self, new TypesCache(self.Version, array));
        return array;
    }

    // Web IDL overload resolution: one argument selects add(File), two select
    // add(DOMString, DOMString).
    private static partial JsValue DataTransferItemListAdd(JsRealm realm, DataTransferItemList self, JsValue[] args)
    {
        if (args.Length >= 2)
        {
            var data = IdlMarshal.ToDomString(realm, args[0]);
            var type = IdlMarshal.ToDomString(realm, args[1]);
            return IdlInterfaces.Wrap(realm, self.Add(data, type));
        }

        return IdlInterfaces.Wrap(realm, self.Add(IdlMarshal.ToInterface<WebFile>(realm, args[0], "File")));
    }

    private static partial JsValue DataTransferItemGetAsString(JsRealm realm, DataTransferItem self, JsValue[] args)
    {
        var callback = args[0];
        if (callback.IsNullish)
        {
            return JsValue.Undefined;
        }

        if (!AbstractOperations.IsCallable(callback))
        {
            throw new JsThrow(realm.NewTypeError("Failed to execute 'getAsString' on 'DataTransferItem': The callback provided as parameter 1 is not a function."));
        }

        if (self.StringData is not { } data)
        {
            return JsValue.Undefined;
        }

        FileApiBinding.QueueTask(realm, () =>
        {
            try
            {
                AbstractOperations.Call(realm.ActiveVm, callback, JsValue.Undefined, [JsValue.String(data)]);
            }
            catch (JsThrow ex)
            {
                ErrorReporting.Report(realm, ex.Value, ex, "Uncaught (in FunctionStringCallback)");
            }
        });
        return JsValue.Undefined;
    }

    private sealed class InputFiles(WebFileList list) : FormFileList
    {
        public WebFileList List { get; } = list;

        public override string? FirstName => List.Item(0)?.Name;

        public override IEnumerable<FormFile> Files
        {
            get
            {
                foreach (var file in List.Files)
                {
                    yield return new WebFormFile(file, file.Name);
                }
            }
        }
    }

    private static partial JsValue GetHTMLInputElementFiles(JsRealm realm, Element self, JsObject wrapper)
    {
        if (HtmlInputTypes.TypeOf(self) != "file")
        {
            return JsValue.Null;
        }

        var files = self.FormState.SelectedFiles ??= new InputFiles(WebFileList.Of([]));
        return IdlInterfaces.Wrap(realm, ((InputFiles)files).List);
    }

    // HTML: on setting, a FileList replaces the selection of a file input,
    // and null changes nothing.
    private static partial void SetHTMLInputElementFiles(JsRealm realm, Element self, JsObject wrapper, JsValue value)
    {
        var files = IdlMarshal.ToNullableInterface<WebFileList>(realm, value, "FileList");
        if (files is not null && HtmlInputTypes.TypeOf(self) == "file")
        {
            self.FormState.SelectedFiles = new InputFiles(files);
            self.NoteFormStateChanged();
        }
    }

    // One ArrayBuffer per finished read, so that `result` returns the same object each time.
    private static readonly ConditionalWeakTable<FileReaderResult, JsObject> ResultBuffers = [];

    private static partial Func<WebFileReader> ConstructFileReader(JsRealm realm, JsValue[] args) => () => new WebFileReader();

    private static partial JsValue FileReaderReadAsArrayBuffer(JsRealm realm, WebFileReader self, JsObject wrapper, WebBlob blob) =>
        StartRead(realm, self, blob, new FileReadFormat.ArrayBuffer());

    private static partial JsValue FileReaderReadAsBinaryString(JsRealm realm, WebFileReader self, JsObject wrapper, WebBlob blob) =>
        StartRead(realm, self, blob, new FileReadFormat.BinaryString());

    private static partial JsValue FileReaderReadAsText(JsRealm realm, WebFileReader self, JsObject wrapper, WebBlob blob, string? encoding) =>
        StartRead(realm, self, blob, new FileReadFormat.Text(encoding));

    private static partial JsValue FileReaderReadAsDataURL(JsRealm realm, WebFileReader self, JsObject wrapper, WebBlob blob) =>
        StartRead(realm, self, blob, new FileReadFormat.DataUrl());

    private static partial JsValue FileReaderAbort(JsRealm realm, WebFileReader self, JsObject wrapper)
    {
        if (self.Abort() is not { } aborted)
        {
            return JsValue.Undefined;
        }

        FireProgress(realm, self, "abort", 0, aborted.Total);
        if (self.State != FileReaderState.Loading)
        {
            FireProgress(realm, self, "loadend", 0, aborted.Total);
        }

        return JsValue.Undefined;
    }

    private static partial JsValue FileReaderResult(JsRealm realm, WebFileReader self, JsObject wrapper) => self.Result switch
    {
        Starling.Net.FileReaderResult.Text text => JsValue.String(text.Value),
        Starling.Net.FileReaderResult.Buffer buffer => JsValue.Object(ResultBuffers.GetValue(buffer,
            _ => Js.Intrinsics.ArrayBufferCtor.FromBytes(realm, buffer.Bytes.Span))),
        _ => JsValue.Null,
    };

    // Reads come from bytes already in memory, so no read fails.
    private static partial JsValue FileReaderError(JsRealm realm, WebFileReader self, JsObject wrapper) => JsValue.Null;

    // File API "read operation": loadstart, then progress for a non-empty
    // blob, then load and loadend together. A task of a read
    // that was aborted or replaced does nothing.
    private static JsValue StartRead(JsRealm realm, WebFileReader self, WebBlob blob, FileReadFormat format)
    {
        if (self.Start(blob, format) is not { } read)
        {
            throw new JsThrow(DomExceptionBinding.Make(realm, "InvalidStateError", "Failed to execute 'read' on 'FileReader': The object is already busy reading Blobs."));
        }

        var post = FileApiBinding.ReadTasks(realm);
        post(() =>
        {
            if (self.IsCurrent(read))
            {
                FireProgress(realm, self, "loadstart", 0, read.Total);
            }
        });
        if (read.Total > 0)
        {
            post(() =>
            {
                if (self.IsCurrent(read))
                {
                    FireProgress(realm, self, "progress", read.Total, read.Total);
                }
            });
        }

        post(() =>
        {
            if (!self.IsCurrent(read))
            {
                return;
            }

            self.Complete(read);
            FireProgress(realm, self, "load", read.Total, read.Total);
            if (self.State != FileReaderState.Loading)
            {
                FireProgress(realm, self, "loadend", read.Total, read.Total);
            }
        });
        return JsValue.Undefined;
    }

    private static void FireProgress(JsRealm realm, WebFileReader reader, string type, int loaded, int total) =>
        WebSocketBinding.Fire(WebSocketBinding.Target(realm, reader), new Starling.Dom.Events.ProgressEvent(type)
        {
            Loaded = loaded,
            Total = total,
            LengthComputable = true,
        });

    private static partial Func<DragEvent> ConstructDragEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = EventsBindings.Arguments(realm, args, "DragEvent", "DragEventInit");
        var eventInit = init.EventInit();
        var ui = init.UiEventInit();
        var modifiers = init.Modifiers();
        var mouse = init.MouseEventInit();
        var data = init.Get("dataTransfer");
        var dataTransfer = data.IsNullish ? null : IdlMarshal.ToInterface<DataTransfer>(realm, data, "DataTransfer");
        return () => new DragEvent(type, eventInit)
        {
            Detail = ui.Detail,
            View = ui.View,
            Which = ui.Which,
            Modifiers = modifiers,
            Button = mouse.Button,
            Buttons = mouse.Buttons,
            ClientX = mouse.ClientX,
            ClientY = mouse.ClientY,
            RelatedTarget = mouse.RelatedTarget,
            ScreenX = mouse.ScreenX,
            ScreenY = mouse.ScreenY,
            MovementX = mouse.MovementX,
            MovementY = mouse.MovementY,
            DataTransfer = dataTransfer,
        };
    }

    private static partial Func<ClipboardEvent> ConstructClipboardEvent(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "ClipboardEvent", "constructor");
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "ClipboardEventInit");
        var eventInit = EventTargetBinding.ReadInit(init is null ? JsValue.Undefined : JsValue.Object(init));
        var data = IdlMarshal.DictionaryMember(realm, init, "clipboardData");
        var clipboardData = data.IsNullish ? null : IdlMarshal.ToInterface<DataTransfer>(realm, data, "DataTransfer");
        return () => new ClipboardEvent(type, eventInit) { ClipboardData = clipboardData };
    }

    private static partial Func<ScriptClipboardItem> ConstructClipboardItem(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "ClipboardItem", "constructor");
        var entries = ToRecord(realm, args[0]);
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "ClipboardItemOptions");
        var styleValue = IdlMarshal.DictionaryMember(realm, options, "presentationStyle");
        var style = styleValue.IsUndefined ? PresentationStyle.Unspecified : IdlMarshal.ToDomString(realm, styleValue) switch
        {
            "unspecified" => PresentationStyle.Unspecified,
            "inline" => PresentationStyle.Inline,
            "attachment" => PresentationStyle.Attachment,
            var other => throw new JsThrow(realm.NewTypeError($"Failed to construct 'ClipboardItem': '{other}' is not a valid PresentationStyle.")),
        };

        if (entries.Count == 0)
        {
            throw new JsThrow(realm.NewTypeError("Failed to construct 'ClipboardItem': the items record is empty."));
        }

        var representations = new List<(ClipboardFormat, ClipboardItemData)>();
        foreach (var (key, value) in entries)
        {
            var format = ClipboardFormat.Parse(key)
                ?? throw new JsThrow(realm.NewTypeError($"Failed to construct 'ClipboardItem': '{key}' is not a valid MIME type."));
            if (representations.Exists(r => r.Item1.Matches(format)))
            {
                throw new JsThrow(realm.NewTypeError($"Failed to construct 'ClipboardItem': '{key}' appears twice."));
            }

            representations.Add((format, new ClipboardItemData.Script(StreamPromises.ResolvedWith(realm, value))));
        }

        return () => ScriptClipboardItem.FromScript(representations, style);
    }

    // Web IDL record<DOMString, T>: the enumerable own string-keyed properties in order.
    private static List<(string Key, JsValue Value)> ToRecord(JsRealm realm, JsValue value)
    {
        var record = new List<(string, JsValue)>();
        if (value.IsNullish)
        {
            return record;
        }

        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Failed to construct 'ClipboardItem': the items argument is not an object."));
        }

        var source = value.AsObject;
        foreach (var key in source.OwnPropertyKeys.ToList())
        {
            if (key.IsSymbol || source.GetOwnPropertyDescriptor(key) is not { Enumerable: true })
            {
                continue;
            }

            record.Add((key.ToString(), source.Get(key)));
        }

        return record;
    }

    private static partial JsValue ClipboardItemTypes(JsRealm realm, ScriptClipboardItem self, JsObject wrapper) =>
        self.TypesArray ??= IdlMarshal.FrozenArray(realm, [.. self.Representations.Select(r => JsValue.String(r.Format.Name))]);

    private static partial JsValue ClipboardItemGetType(JsRealm realm, ScriptClipboardItem self, JsObject wrapper, string type) =>
        PromiseFor(realm, promise =>
        {
            var requested = ClipboardFormat.Parse(type)
                ?? throw new JsThrow(realm.NewTypeError($"Failed to execute 'getType' on 'ClipboardItem': '{type}' is not a valid MIME type."));
            if (self.Source is { } source && source.Store.ChangeCount != source.ChangeCount)
            {
                throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The clipboard has changed since the item was read.");
            }

            foreach (var (format, data) in self.Representations)
            {
                if (!format.Matches(requested))
                {
                    continue;
                }

                switch (data)
                {
                    case ClipboardItemData.Stored stored:
                        StreamPromises.Resolve(realm, promise, IdlInterfaces.Wrap(realm, stored.Blob));
                        break;
                    case ClipboardItemData.Script script:
                        StreamPromises.Upon(realm, script.Promise,
                            value => StreamPromises.Resolve(realm, promise, IdlInterfaces.Wrap(realm, ToBlob(realm, value, format))),
                            _ => StreamPromises.Reject(realm, promise, DomExceptionBinding.Make(realm, "NotFoundError", $"The data for '{type}' was rejected.")));
                        break;
                }

                return;
            }

            throw DomExceptionBinding.Throw(realm, "NotFoundError", $"The item has no '{type}' representation.");
        });

    private static partial JsValue ClipboardItemStaticSupports(JsRealm realm, string type) =>
        JsValue.Boolean(ClipboardFormat.Supports(type));

    // (DOMString or Blob): a string becomes a UTF-8 blob of the representation's type.
    private static WebBlob ToBlob(JsRealm realm, JsValue value, ClipboardFormat format) =>
        IdlInterfaces.Unwrap<WebBlob>(value)
            ?? new WebBlob(System.Text.Encoding.UTF8.GetBytes(IdlMarshal.ToDomString(realm, value)), format.MimeType.Serialize());

    private static partial JsValue ClipboardReadText(JsRealm realm, WindowClipboard self, JsObject wrapper) =>
        PromiseFor(realm, promise => FileApiBinding.QueueTask(realm, () =>
        {
            if (!self.MayRead)
            {
                StreamPromises.Reject(realm, promise, DomExceptionBinding.Make(realm, "NotAllowedError", "Reading the clipboard requires a user gesture."));
            }
            else if (self.Store.ReadText() is { } text)
            {
                StreamPromises.Resolve(realm, promise, JsValue.String(text));
            }
            else
            {
                StreamPromises.Reject(realm, promise, DomExceptionBinding.Make(realm, "NotFoundError", "The clipboard holds no text."));
            }
        }));

    private static partial JsValue ClipboardWriteText(JsRealm realm, WindowClipboard self, JsObject wrapper, string data) =>
        PromiseFor(realm, promise => FileApiBinding.QueueTask(realm, () =>
        {
            if (!self.MayWrite)
            {
                StreamPromises.Reject(realm, promise, DomExceptionBinding.Make(realm, "NotAllowedError", "Writing the clipboard requires a user gesture."));
                return;
            }

            self.Store.WriteText(data);
            StreamPromises.Resolve(realm, promise, JsValue.Undefined);
        }));

    private static partial JsValue ClipboardRead(JsRealm realm, WindowClipboard self, JsValue[] args) =>
        PromiseFor(realm, promise =>
        {
            var formats = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "ClipboardUnsanitizedFormats");
            var unsanitized = IdlMarshal.DictionaryMember(realm, formats, "unsanitized");
            var requested = unsanitized.IsUndefined ? [] : IdlMarshal.ToSequence(realm, unsanitized, item => IdlMarshal.ToDomString(realm, item));

            // Starling keeps clipboard data as written and offers no unsanitized formats.
            if (requested.Count > 0)
            {
                throw DomExceptionBinding.Throw(realm, "NotAllowedError", $"'{requested[0]}' is not an unsanitized format this clipboard offers.");
            }

            FileApiBinding.QueueTask(realm, () =>
            {
                if (!self.MayRead)
                {
                    StreamPromises.Reject(realm, promise, DomExceptionBinding.Make(realm, "NotAllowedError", "Reading the clipboard requires a user gesture."));
                    return;
                }

                var snapshot = new ClipboardSnapshot(self.Store, self.Store.ChangeCount);
                var items = self.Store.Items.Select(entry => IdlInterfaces.Wrap(realm, ScriptClipboardItem.FromClipboard(entry, snapshot)));
                StreamPromises.Resolve(realm, promise, JsValue.Object(new JsArray(realm, [.. items])));
            });
        });

    private static partial JsValue ClipboardWrite(JsRealm realm, WindowClipboard self, JsValue[] args) =>
        PromiseFor(realm, promise =>
        {
            var items = IdlMarshal.ToSequence(realm, args[0], item => IdlMarshal.ToInterface<ScriptClipboardItem>(realm, item, "ClipboardItem"));
            FileApiBinding.QueueTask(realm, () =>
            {
                if (!self.MayWrite)
                {
                    StreamPromises.Reject(realm, promise, DomExceptionBinding.Make(realm, "NotAllowedError", "Writing the clipboard requires a user gesture."));
                    return;
                }

                WriteItems(realm, self, items, promise);
            });
        });

    private static void WriteItems(JsRealm realm, WindowClipboard self, List<ScriptClipboardItem> items, JsPromise promise)
    {
        var pending = new List<JsPromise>();
        foreach (var item in items)
        {
            foreach (var (_, data) in item.Representations)
            {
                pending.Add(data switch
                {
                    ClipboardItemData.Script script => script.Promise,
                    ClipboardItemData.Stored stored => StreamPromises.ResolvedWith(realm, IdlInterfaces.Wrap(realm, stored.Blob)),
                    _ => throw new InvalidOperationException(),
                });
            }
        }

        StreamPromises.Upon(realm, StreamPromises.WaitForAll(realm, pending), values =>
        {
            var array = (JsArray)values.AsObject;
            var entries = new List<ClipboardEntry>();
            int index = 0;
            foreach (var item in items)
            {
                var representations = new List<ClipboardRepresentation>();
                foreach (var (format, _) in item.Representations)
                {
                    var value = array[index++];
                    if (!format.IsWritable)
                    {
                        StreamPromises.Reject(realm, promise, DomExceptionBinding.Make(realm, "NotAllowedError", $"'{format.Name}' cannot be written to the clipboard."));
                        return;
                    }

                    try
                    {
                        representations.Add(new ClipboardRepresentation(format, ToBlob(realm, value, format)));
                    }
                    catch (JsThrow ex)
                    {
                        StreamPromises.Reject(realm, promise, ex.Value);
                        return;
                    }
                }

                entries.Add(new ClipboardEntry(representations, item.PresentationStyle));
            }

            self.Store.Write(entries);
            StreamPromises.Resolve(realm, promise, JsValue.Undefined);
        }, _ => StreamPromises.Reject(realm, promise, DomExceptionBinding.Make(realm, "NotAllowedError", "A clipboard item's data was rejected.")));
    }

    // A promise-returning operation: a thrown error rejects the promise.
    private static JsValue PromiseFor(JsRealm realm, Action<JsPromise> body)
    {
        var promise = StreamPromises.New(realm);
        try
        {
            body(promise);
        }
        catch (JsThrow ex)
        {
            StreamPromises.Reject(realm, promise, ex.Value);
        }

        return JsValue.Object(promise);
    }
}
