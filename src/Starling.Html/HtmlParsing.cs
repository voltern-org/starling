// SPDX-License-Identifier: Apache-2.0
namespace Starling.Html;

/// <summary>
/// Settable holder for the active <see cref="IHtmlParserBackend"/>. Every parse
/// path, including fragment parsing in <c>Starling.Bindings</c>, reads it.
/// </summary>
public static class HtmlParsing
{
    /// <summary>The active backend. The default is the Starling parser.</summary>
    public static IHtmlParserBackend Backend { get; set; } = new StarlingHtmlBackend();
}
