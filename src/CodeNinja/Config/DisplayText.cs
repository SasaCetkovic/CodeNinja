using System.Globalization;
using System.Text;

namespace CodeNinja.Config;

/// <summary>
///     The one display rule for settings text shown to the user: the file path, key and message of every
///     <see cref="SettingsValidationException" /> (its constructor applies it), MCP names (server, <c>${VAR}</c>, env and
///     header names, <c>tools</c> sub-keys and unknown MCP keys) in stderr warnings and diagnostics records, the
///     <c>.mcp.json</c> file path in its skip warning and that warning's <c>mcp</c> diagnostics record, the file path and
///     reason in the <c>.claude/settings*.json</c> hooks parse warning and that warning's <c>hook</c> diagnostics record
///     (its <c>file</c> and <c>error</c>), the file path in the <c>warning: ignoring '&lt;key&gt;' in '&lt;file&gt;'</c>
///     line for a Jev key a project settings file may not set and that warning's <c>settings-warning</c> diagnostics record
///     (its <c>file</c>), the user settings path in the <c>hint: this project recommends Jev</c> line, the profile and
///     variable names in the <c>Profile '&lt;name&gt;' not found in settings.</c> message and the
///     <see cref="UnsetEnvironmentVariableException" /> message, and the profile names in the REPL's <c>/profile</c> failure
///     and its <c>Available profiles:</c> list and in the <c>--resume</c> <c>profile '&lt;name&gt;' not found</c> and
///     <c>Cannot use profile '&lt;name&gt;'</c> errors, the exception text after the colon of the <c>/profile</c>
///     <c>Cannot switch to profile '&lt;name&gt;':</c> failure and of the <c>cannot resume session &lt;path&gt;:</c> failure
///     (an unknown or unreadable prompt variant's name and folders among them), the profile text in these REPL lines: the
///     model id in the session banner and the bare <c>/profile</c> reply, and the profile name in that reply, in <c>Switched to profile</c> and in
///     the <c>Resumed session</c> line; the child's profile name in the sub-agent <c>Agent &lt;id&gt;: started:</c> status
///     line, in the REPL and in one-shot runs; and the settings text in the profile listing (<c>profiles</c>,
///     <c>
///         profiles
///         list
///     </c>
///     and <c>--list-profiles</c>): profile names, model ids, endpoints, the other profile strings, and
///     <c>extras</c> keys and values after secret redaction. Outside settings, it also applies to the session id, read
///     from the session file's header,
///     in the <c>Resumed session</c> line; to the user-typed id in the <c>session not found:</c> error of
///     <c>/resume</c> and <c>--resume</c>; to the command word, as typed, in the REPL's <c>Unknown command:</c> line; to
///     the <c>--mode</c> value in the <c>Unknown mode</c> error and the <c>--output-format</c> value in the
///     <c>Unknown output format</c> error; to
///     the child id in every sub-agent <c>Agent &lt;id&gt;:</c> status line and the model-written description
///     in its <c>started:</c> line, in the REPL and in one-shot runs; to the header <c>schema</c>, line type
///     and message role that the <c>session file corrupt:</c> resume error quotes from the session file, and
///     to the exception text after that error's <c>unreadable message:</c>; to every tool activity call line
///     and outcome line (<c>ToolActivityRenderer</c>, FR21), before it is cut to the terminal width; and, for prompt files
///     (FR23, FR24), to the paths and reasons in the seeding warnings (<c>warning: cannot write prompt folder</c>,
///     <c>cannot lock prompt folder</c>, <c>cannot write prompt</c> and <c>cannot write prompt manifest</c>) of sessions and
///     <c>codeninja prompt</c>, to the one-line <c>Unknown prompt variant</c> or <c>cannot read prompt</c> startup error, and
///     to every other stderr line of <c>codeninja prompt</c>: its folder and file read warnings, the unknown, invalid and
///     not-shipped name errors, the file write, lock and editor failures, the <c>reset</c> confirmation and the
///     <c>note: &lt;path&gt; overrides this prompt</c> line or the <c>warning: cannot read prompt</c> line in its place.
///     <c>prompt show</c> writes the prompt bytes unlabelled, like <c>cat</c>. For the ChatGPT sign-in (FR32), it applies to
///     every stderr line of <c>codeninja login chatgpt</c> and <c>codeninja logout chatgpt</c> and to the <c>login status</c>
///     stdout line: the credentials and Codex file paths, the account email and plan, the authorize URL, the OAuth
///     <c>error</c> and <c>error_description</c> fields (from a token, device-code or refresh response, and from the
///     browser callback), network failure messages, the Codex unusable reasons, the store write, delete and lock failures,
///     and the <c>warning:</c> lines for an unreadable or corrupt credentials file or a refresh that could not be saved.
/// </summary>
public static class DisplayText
{
    /// <summary>
    ///     Makes settings text safe to show; applying it again to its own output changes nothing. Line endings, as
    ///     <see cref="string.ReplaceLineEndings(string)" /> defines them (CR, LF, CRLF, FF, NEL, LS, PS), become one space.
    ///     Then every remaining Unicode scalar value in category Control (C0, DEL, C1) or Format (for example bidi
    ///     controls, zero-width characters, BOM and tag characters) becomes one <c>_</c>; a surrogate pair is one scalar.
    ///     That includes joiners between emoji: the zero-width joiner (U+200D) is a format character, so a family emoji
    ///     sequence shows its parts separated by <c>_</c>. Only Control and Format characters are replaced; everything
    ///     else, including printable non-ASCII text, emoji, combining marks and lone surrogates, is kept, so a label does
    ///     not rule out look-alike names (for example Latin and Cyrillic letters that render the same). The label is lossy,
    ///     so distinct names can share one; it is for output only, and stored names, keys and tool aliases never change.
    /// </summary>
    public static string Safe(string name)
    {
        // Printable ASCII holds no line ending and no Control or Format character: nothing to replace.
        if (!name.AsSpan().ContainsAnyExceptInRange(' ', '~'))
        {
            return name;
        }

        var text = name.ReplaceLineEndings(" ");
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length;)
        {
            var length = char.IsSurrogatePair(text, i) ? 2 : 1;
            if (CharUnicodeInfo.GetUnicodeCategory(text, i) is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(text, i, length);
            }

            i += length;
        }

        return builder.ToString();
    }

    /// <summary>
    ///     The text on one line: its lines (split at CR and LF) trimmed, blank ones dropped, and the rest joined by one
    ///     space. Used for exception messages and reasons inside one-line results and status lines.
    /// </summary>
    public static string OneLine(string text)
    {
        if (!text.AsSpan().ContainsAny('\r', '\n'))
        {
            return text.Trim();
        }

        return string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
