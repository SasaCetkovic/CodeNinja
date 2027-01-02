using System.CommandLine;
using System.ComponentModel;
using System.Runtime.InteropServices;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

// Deliberately separate from session startup. Don't probe Git, seed a home, resolve a profile or
// consult project trust on the host. Even the normal CLI's startup checks run inside the worker.
internal static class IsolatedCommand
{
    internal static Command Create(IStandardStreams streams)
    {
        var port = new Option<int>("--proxy-port") { Required = true, Description = "Approved 127.0.0.1 chat-completions gateway port" };
        var model = new Option<string>("--model") { Required = true, Description = "Only model permitted through the gateway" };
        var mode = new Option<string>("--mode") { Description = "ask (default), plan or edit" };
        var trust = new Option<bool>("--trust-project") { Description = "Enable project integrations inside this container" };
        var restricted = new Option<bool>("--restricted") { Description = "Ignore project configuration and integrations (default)" };
        var prompt = new Option<string>("--prompt", "-p") { Description = "One-shot prompt; otherwise read stdin or open the REPL" };
        var systemPrompt = CommandLineBuilder.CreateSystemPromptOption();
        var format = new Option<string>("--output-format") { Description = "One-shot output: text (default) or jsonl" };
        var harness = new Option<string>("--harness") { Description = "Tool preset: standard, lean, minimal (trusted only) or custom" };
        var command = new Command("isolated", "Run the current directory in a disposable local Docker container")
        {
            port, model, mode, trust, restricted, prompt, systemPrompt, format, harness
        };
        command.SetAction(async (args, token) =>
        {
            if (args.Tokens[0].Value != "isolated")
            {
                streams.Error.WriteLine("Place isolated first, followed by its options; root session options are not inherited.");
                return 2;
            }

            var modelName = args.GetValue(model)!;
            var proxyPort = args.GetValue(port);
            var output = args.GetValue(format) ?? "text";
            var text = args.GetValue(prompt);
            var trusted = args.GetValue(trust);
            if (proxyPort is < 1 or > 65535 || modelName.Length is 0 or > 256 ||
                !modelName.All(c => char.IsAsciiLetterOrDigit(c) || "._:/-".Contains(c)))
            {
                streams.Error.WriteLine("Specify --proxy-port 1..65535 and --model with 1..256 ASCII letters, digits or ._:/-");
                return 2;
            }

            if (trusted && args.GetValue(restricted))
            {
                streams.Error.WriteLine("Choose --trust-project or --restricted, not both.");
                return 2;
            }

            if (!AgentModes.TryParse(args.GetValue(mode) ?? "ask", out var permission) ||
                output is not ("text" or "jsonl") || text is not null && string.IsNullOrWhiteSpace(text))
            {
                streams.Error.WriteLine("Expected --mode ask|plan|edit, --output-format text|jsonl and a nonempty prompt when supplied.");
                return 2;
            }

            // docker exec -i can make terminal input look like a pipe when stdout is redirected.
            var system = args.GetValue(systemPrompt);
            if (!SessionCommand.CheckOneShotPrompt(text, system, output == "jsonl", streams))
            {
                return 2;
            }

            var preset = args.GetValue(harness);
            if (preset is not null && !HarnessSettings.IsPreset(preset))
            {
                streams.Error.WriteLine("Expected --harness standard|lean|minimal|custom.");
                return 2;
            }
            if (preset == "minimal" && (!trusted || permission == AgentMode.Plan))
            {
                streams.Error.WriteLine("minimal requires --trust-project and ask or edit mode; plan requires Write.");
                return 2;
            }

            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            {
                streams.Error.WriteLine("Docker isolation requires a Linux or macOS host. No local fallback.");
                return 2;
            }

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            void Stop(PosixSignalContext context)
            {
                context.Cancel = true;
                lifetime.Cancel();
            }

            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
            using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
            using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Stop);
            try
            {
                var options = new DockerSession(proxyPort, modelName, trusted, permission, output, text, preset, system);
                return await options.RunAsync(streams, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return 130;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
                or HttpRequestException or OperationCanceledException or InvalidDataException)
            {
                streams.Error.WriteLine("Docker isolation failed. Check the local daemon, codeninja-isolation:1 image, workspace and model gateway. No local fallback.");
                return 2;
            }
        });
        return command;
    }
}
