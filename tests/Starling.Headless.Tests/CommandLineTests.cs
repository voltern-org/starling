// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;

namespace Starling.Headless.Tests;

[TestClass]
public sealed class CommandLineTests
{
    [TestMethod]
    public async Task Help_after_a_command_shows_that_commands_options()
    {
        var (exitCode, output, error) = await InvokeAsync("render", "--help");

        exitCode.Should().Be(0);
        output.Should().Contain("render <url-or-file> [options]").And.Contain("--frame-step").And.Contain("[default: 800x600]");
        error.Should().BeEmpty();
    }

    [TestMethod]
    public async Task Version_prints_to_stdout()
    {
        var (exitCode, output, _) = await InvokeAsync("--version");

        exitCode.Should().Be(0);
        output.Should().NotBeNullOrWhiteSpace();
    }

    [TestMethod]
    [DataRow(new[] { "render", "page.html", "-o" }, "-o", "starling render --help")]
    [DataRow(new[] { "render" }, "url-or-file", "starling render --help")]
    [DataRow(new[] { "render", "page.html", "--viewport", "0x600" }, "--viewport", "starling render --help")]
    [DataRow(new[] { "render", "page.html", "--frames", "0" }, "--frames", "starling render --help")]
    [DataRow(new[] { "render", "page.html", "--frame-step", "soon" }, "--frame-step", "starling render --help")]
    [DataRow(new[] { "tokenize" }, "file", "starling tokenize --help")]
    [DataRow(new[] { "parse", "page.html" }, "parse", "starling --help")]
    [DataRow(new[] { "completion", "tcsh" }, "tcsh", "starling completion --help")]
    public async Task Usage_errors_exit_2_with_the_error_on_stderr_only(string[] args, string named, string helpHint)
    {
        var (exitCode, output, error) = await InvokeAsync(args);

        exitCode.Should().Be(Program.ExitUsage);
        output.Should().BeEmpty();
        error.Should().Contain(named).And.Contain(helpHint);
    }

    [TestMethod]
    public void Options_may_come_before_the_url()
    {
        var parseResult = Program.Parse(["browse", "--allow-local-files", "page.html"]);

        parseResult.Errors.Should().BeEmpty();
        parseResult.GetValue<bool>("--allow-local-files").Should().BeTrue();
        parseResult.GetValue<string>("url-or-file").Should().Be("page.html");
    }

    [TestMethod]
    [DataRow("16", 16L)]
    [DataRow("40ms", 40L)]
    [DataRow("0.5s", 500L)]
    public void Frame_step_reads_milliseconds_and_seconds(string value, long expectedMs)
    {
        var parseResult = Program.Parse(["render", "page.html", "--frame-step", value]);

        parseResult.Errors.Should().BeEmpty();
        parseResult.GetValue<long>("--frame-step").Should().Be(expectedMs);
    }

    [TestMethod]
    public void An_at_sign_argument_is_a_path_not_a_response_file()
    {
        var parseResult = Program.Parse(["tokenize", "@page.html"]);

        parseResult.Errors.Should().BeEmpty();
        parseResult.GetValue<string>("file").Should().Be("@page.html");
    }

    [TestMethod]
    [DataRow("bash", "complete -o default -F _starling_complete starling")]
    [DataRow("zsh", "compdef _starling starling")]
    [DataRow("fish", "complete -c starling")]
    [DataRow("powershell", "Register-ArgumentCompleter -Native -CommandName starling")]
    public async Task Completion_prints_the_script_that_registers_starling(string shell, string registration)
    {
        var (exitCode, output, error) = await InvokeAsync("completion", shell);

        exitCode.Should().Be(0);
        output.Should().Contain(registration).And.Contain("[suggest:");
        error.Should().BeEmpty();
    }

    // The completion scripts send the text after "starling" and the cursor position in it.
    [TestMethod]
    [DataRow("", new[] { "render", "browse", "tokenize", "completion" })]
    [DataRow("render x.html --vi", new[] { "--viewport" })]
    [DataRow("completion ", new[] { "bash", "zsh", "fish", "powershell" })]
    public async Task Suggest_query_returns_what_the_completion_scripts_offer(string line, string[] expected)
    {
        var (exitCode, output, _) = await InvokeAsync($"[suggest:{line.Length}]", line);

        exitCode.Should().Be(0);
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Should().Contain(expected);
    }

    private static async Task<(int ExitCode, string Output, string Error)> InvokeAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await Program.InvokeAsync(args, output, error);
        return (exitCode, output.ToString(), error.ToString());
    }
}
