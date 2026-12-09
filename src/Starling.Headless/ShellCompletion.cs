// SPDX-License-Identifier: Apache-2.0
namespace Starling.Headless;

/// <summary>
/// Tab-completion scripts that <c>starling completion &lt;shell&gt;</c> prints. Each script sends the
/// text before the cursor, without the command name, to <c>starling "[suggest:N]" "&lt;text&gt;"</c>,
/// where N is the cursor position in that text. When no suggestion matches, the shell completes
/// file names, because most commands take a file.
/// </summary>
internal static class ShellCompletion
{
    public static IReadOnlyList<string> Shells { get; } = ["bash", "zsh", "fish", "powershell"];

    public static string Script(string shell) => shell switch
    {
        "bash" => Bash,
        "zsh" => Zsh,
        "fish" => Fish,
        "powershell" => PowerShell,
        _ => throw new ArgumentOutOfRangeException(nameof(shell), shell, null),
    };

    private const string Bash = """
        # bash completion for starling. Load it with: eval "$(starling completion bash)"
        _starling_complete() {
            local line="${COMP_LINE:0:COMP_POINT}"
            line="${line#"${line%%[![:space:]]*}"}"
            if [[ "$line" == *[[:space:]]* ]]; then line="${line#*[[:space:]]}"; else line=""; fi
            local IFS=$'\n'
            COMPREPLY=($(compgen -W "$(starling "[suggest:${#line}]" "$line" 2>/dev/null)" -- "${COMP_WORDS[COMP_CWORD]}"))
        }
        complete -o default -F _starling_complete starling

        """;

    private const string Zsh = """
        #compdef starling
        # zsh completion for starling. Load it with: source <(starling completion zsh)
        _starling() {
            local line="${(j: :)words[2,CURRENT]}"
            local -a completions
            completions=(${(f)"$(starling "[suggest:${#line}]" "$line" 2>/dev/null)"})
            compadd -- "${completions[@]}" || _files
        }
        compdef _starling starling

        """;

    private const string Fish = """
        # fish completion for starling. Load it with: starling completion fish | source
        function __starling_complete
            set -l tokens (commandline -opc)
            set -e tokens[1]
            set -l current (commandline -ct)
            set -l line (string join ' ' -- $tokens "$current")
            set -l candidates (starling "[suggest:"(string length -- "$line")"]" "$line" 2>/dev/null | string match -v -- '')
            set -l matching (string match -- "$current*" $candidates)
            if set -q matching[1]
                printf '%s\n' $matching
            else
                __fish_complete_path "$current"
            end
        end
        complete -c starling -f -a '(__starling_complete)'

        """;

    private const string PowerShell = """
        # PowerShell completion for starling. Load it with: starling completion powershell | Out-String | Invoke-Expression
        Register-ArgumentCompleter -Native -CommandName starling -ScriptBlock {
            param($wordToComplete, $commandAst, $cursorPosition)
            $start = $commandAst.Extent.StartOffset
            $line = $commandAst.Extent.Text.PadRight($cursorPosition - $start).Substring(0, $cursorPosition - $start)
            $skip = [Math]::Min($commandAst.CommandElements[0].Extent.EndOffset - $start + 1, $line.Length)
            $line = $line.Substring($skip)
            $matching = @(starling "[suggest:$($line.Length)]" "$line" 2>$null | Where-Object { $_ -like "$wordToComplete*" })
            foreach ($candidate in $matching) {
                [System.Management.Automation.CompletionResult]::new($candidate, $candidate, 'ParameterValue', $candidate)
            }
        }

        """;
}
