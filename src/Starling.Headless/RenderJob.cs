// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Common;
using Starling.Engine;
using Starling.Ipc;
using Starling.Net;
using Starling.Paint;

namespace Starling.Headless;

/// <summary>Renders one page to PNG files. The CLI runs it in its own process or in a render worker.</summary>
internal static class RenderJob
{
    public static RenderOptions Options(RenderJobRequest job) =>
        new(new ViewportSize(job.Width, job.Height), job.FontSize)
        {
            LocalFiles = job.AllowLocalFiles ? LocalFileAccess.PageDirectory : LocalFileAccess.Strict,
        };

    public static async Task<Result<RenderJobCompleted, RenderJobFailed>> RunAsync(
        StarlingEngine engine, RenderJobRequest job, CancellationToken ct)
    {
        var layout = await engine.LayoutPageAsync(job.Url, Options(job), ct);
        if (layout.IsErr)
        {
            return Result<RenderJobCompleted, RenderJobFailed>.Err(new RenderJobFailed(layout.Error.Message));
        }

        using var page = layout.Value;
        if (job.DumpLayout)
        {
            DumpLayout(page.Root, 0);
        }

        try
        {
            var files = job.Frames > 1 ? RenderFrames(engine, page, job, ct) : [RenderOne(engine, page, job.OutputPath)];
            return Result<RenderJobCompleted, RenderJobFailed>.Ok(new RenderJobCompleted(files, page.HttpStatus));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result<RenderJobCompleted, RenderJobFailed>.Err(new RenderJobFailed($"render failed: {ex.Message}"));
        }
    }

    /// <summary>The path of frame <paramref name="index"/> of <paramref name="frames"/> for an output template.</summary>
    public static string FramePath(string outputTemplate, int index, int frames)
    {
        var pad = frames.ToString(CultureInfo.InvariantCulture).Length;
        var dir = Path.GetDirectoryName(outputTemplate);
        var ext = Path.GetExtension(outputTemplate);
        if (string.IsNullOrEmpty(ext))
        {
            ext = ".png";
        }

        var name = $"{Path.GetFileNameWithoutExtension(outputTemplate)}{index.ToString("D" + pad, CultureInfo.InvariantCulture)}{ext}";
        return string.IsNullOrEmpty(dir) ? name : Path.Combine(dir, name);
    }

    private static RenderedFile RenderOne(StarlingEngine engine, LaidOutPage page, string outputPath)
    {
        var ok = engine.CaptureToPng(page, outputPath, nowMs: 0, fullPage: false);
        return new RenderedFile(ok.OutputPath, ok.Width, ok.Height, 0);
    }

    // The animation and transition engines on the retained page carry their state between calls, so CSS animations
    // sample correctly across the sequence.
    private static RenderedFile[] RenderFrames(StarlingEngine engine, LaidOutPage page, RenderJobRequest job, CancellationToken ct)
    {
        var files = new RenderedFile[job.Frames];
        var dir = Path.GetDirectoryName(job.OutputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        for (var i = 0; i < job.Frames; i++)
        {
            ct.ThrowIfCancellationRequested();
            var nowMs = i * job.FrameStepMs;
            using var bitmap = engine.RenderFrame(page, nowMs);
            var path = FramePath(job.OutputPath, i, job.Frames);
            bitmap.SaveAsPng(path);
            files[i] = new RenderedFile(path, bitmap.Width, bitmap.Height, nowMs);
        }

        return files;
    }

    /// <summary>
    /// Prints the laid-out box tree to stderr, one indented line per box with its element and frame in page
    /// coordinates. A text box's own frame stays zero, so its line shows its fragment count and summed fragment width.
    /// </summary>
    private static void DumpLayout(Starling.Layout.Box.Box box, int depth)
    {
        var el = box.Element;
        var tag = el?.TagName ?? box.Kind.ToString();
        var cls = el is null ? "" : string.Join(".", el.ClassList);
        var label = string.IsNullOrEmpty(cls) ? tag : $"{tag}.{cls}";
        if (!string.IsNullOrEmpty(el?.Id))
        {
            label += $"#{el!.Id}";
        }

        var txt = "";
        if (box is Starling.Layout.Box.TextBox t)
        {
            var fw = 0d;
            foreach (var fr in t.Fragments)
            {
                fw += fr.Width;
            }

            var preview = t.Text.Length > 30 ? t.Text[..30] : t.Text;
            txt = $" \"{preview}\" frags={t.Fragments.Count} fw={fw:F0}";
        }

        var f = box.Frame;
        Console.Error.WriteLine($"{new string(' ', depth * 2)}{label}{txt}  [x={f.X:F0} y={f.Y:F0} w={f.Width:F0} h={f.Height:F0}]");
        foreach (var c in box.Children)
        {
            DumpLayout(c, depth + 1);
        }
    }
}
