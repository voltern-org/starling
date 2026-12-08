using AwesomeAssertions;
using Starling.Spec;
namespace Starling.Url.Tests;

[TestClass]
public class UrlParserTests
{
    // ----- Basic URL parsing ---------------------------

    [TestMethod]
    public void Parses_file_url_with_absolute_path()
    {
        var r = UrlParser.Parse("file:///tmp/hello.html");
        r.IsOk.Should().BeTrue();
        var u = r.Value;
        u.Scheme.Should().Be("file");
        u.Host.Should().BeNull();
        u.Path.Should().Be("/tmp/hello.html");
        u.IsFile.Should().BeTrue();
    }

    [TestMethod]
    public void Parses_https_url_with_default_port()
    {
        var r = UrlParser.Parse("https://example.com/foo?bar=1#frag");
        r.IsOk.Should().BeTrue();
        var u = r.Value;
        u.Scheme.Should().Be("https");
        u.Host.Should().Be("example.com");
        u.Port.Should().BeNull();
        u.Path.Should().Be("/foo");
        u.Query.Should().Be("bar=1");
        u.Fragment.Should().Be("frag");
    }

    [TestMethod]
    public void Parses_http_url_with_explicit_port()
    {
        var r = UrlParser.Parse("http://localhost:8080/api");
        r.IsOk.Should().BeTrue();
        r.Value.Port.Should().Be(8080);
        r.Value.Host.Should().Be("localhost");
    }

    [TestMethod]
    public void Rejects_empty_input()
        => UrlParser.Parse("").IsErr.Should().BeTrue();

    [TestMethod]
    public void File_url_to_filesystem_path_strips_authority()
    {
        var u = UrlParser.Parse("file:///etc/hosts").Value;
        u.ToFileSystemPath().Should().Be("/etc/hosts");
    }

    // ----- WHATWG URL behaviors ------------------------------

    [TestMethod]
    public void Scheme_is_lowercased()
    {
        UrlParser.Parse("HTTPS://Example.COM/").Value.Scheme.Should().Be("https");
    }

    [TestMethod]
    public void Host_is_lowercased_for_special_schemes()
    {
        UrlParser.Parse("https://Example.COM/").Value.Host.Should().Be("example.com");
    }

    [TestMethod]
    public void Default_port_collapses_to_null()
    {
        // :443 on https is the default and should not be retained.
        UrlParser.Parse("https://example.com:443/").Value.Port.Should().BeNull();
    }

    [TestMethod]
    public void Non_default_port_is_retained()
    {
        UrlParser.Parse("https://example.com:8443/").Value.Port.Should().Be(8443);
    }

    [TestMethod]
    public void Ftp_is_now_a_recognized_special_scheme()
    {
        // FTP is a special scheme under the URL standard.
        var r = UrlParser.Parse("ftp://files.example.com/x");
        r.IsOk.Should().BeTrue();
        r.Value.Scheme.Should().Be("ftp");
        r.Value.IsSpecial.Should().BeTrue();
        r.Value.DefaultPort.Should().Be(21);
    }

    [TestMethod]
    public void Websocket_is_a_recognized_special_scheme()
    {
        UrlParser.Parse("wss://example.com/socket").Value.Scheme.Should().Be("wss");
    }

    [TestMethod]
    public void Userinfo_is_parsed()
    {
        var u = UrlParser.Parse("https://alice:secret@example.com/dashboard").Value;
        u.Username.Should().Be("alice");
        u.Password.Should().Be("secret");
        u.Host.Should().Be("example.com");
        u.Path.Should().Be("/dashboard");
    }

    [TestMethod]
    public void Userinfo_username_only()
    {
        var u = UrlParser.Parse("https://alice@example.com/").Value;
        u.Username.Should().Be("alice");
        u.Password.Should().BeNull();
    }

    [TestMethod]
    public void Path_dot_segments_are_normalized()
    {
        var u = UrlParser.Parse("https://example.com/a/b/../c/./d").Value;
        u.Path.Should().Be("/a/c/d");
    }

    [TestMethod]
    public void Double_dot_above_root_clamps_at_root()
    {
        var u = UrlParser.Parse("https://example.com/../../../foo").Value;
        u.Path.Should().Be("/foo");
    }

    [TestMethod]
    public void Path_percent_encodes_spaces_and_specials()
    {
        var u = UrlParser.Parse("https://example.com/hello world").Value;
        u.Path.Should().Be("/hello%20world");
    }

    [TestMethod]
    public void Query_percent_encodes_spaces()
    {
        var u = UrlParser.Parse("https://example.com/?q=hello world").Value;
        u.Query.Should().Be("q=hello%20world");
    }

    [TestMethod]
    public void Fragment_separated_at_hash()
    {
        var u = UrlParser.Parse("https://example.com/x#frag ment").Value;
        u.Path.Should().Be("/x");
        u.Fragment.Should().Be("frag%20ment");
    }

    [TestMethod]
    public void IPv4_octal_form_is_canonicalized()
    {
        // 0177 = 127 (octal), 0.0.1 = 0.0.1
        var u = UrlParser.Parse("http://0177.0.0.1/").Value;
        u.Host.Should().Be("127.0.0.1");
    }

    [TestMethod]
    public void IPv4_hex_form_is_canonicalized()
    {
        var u = UrlParser.Parse("http://0x7F.0.0.1/").Value;
        u.Host.Should().Be("127.0.0.1");
    }

    [TestMethod]
    public void IPv4_single_number_form_is_canonicalized()
    {
        // 2130706433 = 127.0.0.1 as a single 32-bit number
        var u = UrlParser.Parse("http://2130706433/").Value;
        u.Host.Should().Be("127.0.0.1");
    }

    [TestMethod]
    public void Non_special_scheme_with_opaque_path()
    {
        var u = UrlParser.Parse("mailto:alice@example.com").Value;
        u.Scheme.Should().Be("mailto");
        u.IsSpecial.Should().BeFalse();
        // mailto: doesn't use authority — the rest is an opaque path.
        u.Host.Should().BeNull();
        u.Path.Should().Be("alice@example.com");
    }

    [TestMethod]
    public void Backslash_in_special_scheme_acts_as_slash()
    {
        var u = UrlParser.Parse("http://example.com\\foo\\bar").Value;
        u.Path.Should().Be("/foo/bar");
    }

    [TestMethod]
    public void File_with_localhost_host_collapses_to_null()
    {
        var u = UrlParser.Parse("file://localhost/etc/hosts").Value;
        u.Host.Should().BeNull();
        u.ToFileSystemPath().Should().Be("/etc/hosts");
    }

    [TestMethod]
    public void Extra_slashes_after_special_scheme_are_ignored()
    {
        // Per WHATWG §4.4.1 special-authority-ignore-slashes, `http:///foo`
        // skips the extra '/' and parses 'foo' as the host. Matches
        // Chromium/Firefox/Node URL.
        var u = UrlParser.Parse("http:///foo").Value;
        u.Host.Should().Be("foo");
    }

    [TestMethod]
    public void Invalid_port_returns_error()
    {
        UrlParser.Parse("http://example.com:99999/").IsErr.Should().BeTrue();
    }

    [TestMethod]
    public void Tabs_and_newlines_are_stripped_before_parsing()
    {
        var u = UrlParser.Parse("https://exam\tple.com/fo\no").Value;
        u.Host.Should().Be("example.com");
        u.Path.Should().Be("/foo");
    }

    [TestMethod]
    public void ToString_round_trips_for_normalized_urls()
    {
        UrlParser.Parse("https://example.com/foo?bar#baz").Value.ToString()
            .Should().Be("https://example.com/foo?bar#baz");
        UrlParser.Parse("https://alice:secret@example.com/").Value.ToString()
            .Should().Be("https://alice:secret@example.com/");
    }

    [TestMethod]
    public void Relative_filename_resolves_against_file_base()
    {
        var baseUrl = UrlParser.Parse("file:///tmp/pages/page.html").Value;
        var u = UrlParser.Parse("swatch.png", baseUrl).Value;
        u.Scheme.Should().Be("file");
        u.Path.Should().Be("/tmp/pages/swatch.png");
    }

    [TestMethod]
    public void Relative_filename_resolves_against_https_base()
    {
        var baseUrl = UrlParser.Parse("https://example.com/dir/index.html").Value;
        var u = UrlParser.Parse("logo.png", baseUrl).Value;
        u.Scheme.Should().Be("https");
        u.Host.Should().Be("example.com");
        u.Path.Should().Be("/dir/logo.png");
    }

    [TestMethod]
    public void Absolute_path_resolves_against_base_host()
    {
        var baseUrl = UrlParser.Parse("https://example.com/dir/index.html").Value;
        var u = UrlParser.Parse("/other/img.png", baseUrl).Value;
        u.Host.Should().Be("example.com");
        u.Path.Should().Be("/other/img.png");
    }

    [TestMethod]
    [Spec("url", "https://url.spec.whatwg.org/#relative-slash-state", "4.4")]
    public void Scheme_relative_reference_takes_no_port_or_query_from_the_base()
    {
        var baseUrl = UrlParser.Parse("http://user:pw@127.0.0.1:8000/dir/page.html?q#f").Value;
        UrlParser.Parse("//site.example/path???@#l", baseUrl).Value.ToString()
            .Should().Be("http://site.example/path???@#l");
        UrlParser.Parse("/other", baseUrl).Value.ToString()
            .Should().Be("http://user:pw@127.0.0.1:8000/other");
    }

    [TestMethod]
    [Spec("url", "https://url.spec.whatwg.org/#no-scheme-state", "4.4")]
    public void Fragment_reference_keeps_the_base_authority()
    {
        var baseUrl = UrlParser.Parse("https://user:pw@example.com:8443/page?q#old").Value;
        UrlParser.Parse("#a", baseUrl).Value.ToString()
            .Should().Be("https://user:pw@example.com:8443/page?q#a");
    }

    [TestMethod]
    [Spec("url", "https://url.spec.whatwg.org/#no-scheme-state", "4.4")]
    public void Empty_reference_is_the_base_without_its_fragment()
    {
        var baseUrl = UrlParser.Parse("http://127.0.0.1:8000/dir/page.html?q#f").Value;
        UrlParser.Parse("", baseUrl).Value.ToString().Should().Be("http://127.0.0.1:8000/dir/page.html?q");
        UrlParser.Parse(" ", baseUrl).Value.ToString().Should().Be("http://127.0.0.1:8000/dir/page.html?q");
        UrlParser.Parse("").IsOk.Should().BeFalse();
    }

    [TestMethod]
    [Spec("url", "https://url.spec.whatwg.org/#host-parsing", "3.5")]
    [DataRow("http://ho%01st/")]
    [DataRow("http://a%7Fb/")]
    [DataRow("http://0..0x300/")]
    [DataRow("http://1.2.3.4.5/")]
    [DataRow("https://%C2%AD/")]
    [DataRow("https://example.com%80/")]
    [DataRow("sc://a|b/")]
    public void Hosts_with_forbidden_code_points_or_bad_numbers_fail(string input)
        => UrlParser.Parse(input).IsOk.Should().BeFalse();

    [TestMethod]
    [Spec("url", "https://url.spec.whatwg.org/#no-scheme-state", "4.4")]
    public void Only_a_fragment_resolves_against_an_opaque_path()
    {
        var baseUrl = UrlParser.Parse("mailto:a@b.test").Value;
        UrlParser.Parse("x", baseUrl).IsOk.Should().BeFalse();
        UrlParser.Parse("#f", baseUrl).Value.ToString().Should().Be("mailto:a@b.test#f");
    }

    [TestMethod]
    [DataRow("data:text/html,", "")]
    [DataRow("javascript:", "?q#f")]
    public void A_long_opaque_path_parses_in_linear_time(string prefix, string suffix)
    {
        // A javascript: or data: URL carrying a whole script or page runs to tens of KB.
        var body = new string('a', 40_000) + "\u0001é";
        var input = prefix + body + suffix;
        UrlParser.Parse("data:,warm-up");

        var before = GC.GetAllocatedBytesForCurrentThread();
        var url = UrlParser.Parse(input).Value;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        url.Path.Should().EndWith("a%01%C3%A9");
        url.Path.Length.Should().Be(input.Length - suffix.Length - url.Scheme.Length - 1 + 7);
        allocated.Should().BeLessThan(input.Length * 20L);
    }
}
