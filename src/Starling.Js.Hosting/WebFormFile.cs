// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Net;

namespace Starling.Js.Hosting;

public sealed class WebFormFile(WebBlob blob, string name) : FormFile
{
    public WebBlob Blob { get; } = blob;

    public override string Name { get; } = name;

    public static WebFormData ToFormData(IReadOnlyList<FormDataEntry> entries) => ToFormData(entries, TimeProvider.System);

    public static WebFormData ToFormData(IReadOnlyList<FormDataEntry> entries, TimeProvider clock)
    {
        var data = new WebFormData(clock);
        foreach (var entry in entries)
        {
            switch (entry)
            {
                case FormDataEntry.Text text:
                    data.Append(text.Name, text.Value);
                    break;
                case FormDataEntry.File { Value: WebFormFile file } binary:
                    data.Append(binary.Name, file.Blob, file.Blob is WebFile selected && selected.Name == file.Name ? null : file.Name);
                    break;
                case FormDataEntry.File empty when empty.Value == Empty:
                    var value = new WebFile(default, "application/octet-stream", "", clock.GetUtcNow().ToUnixTimeMilliseconds());
                    data.Append(empty.Name, value, null);
                    break;
                default:
                    throw new InvalidOperationException("A form entry holds a file this realm did not create.");
            }
        }

        return data;
    }
}
