using System.Diagnostics;

string executable = Environment.ProcessPath!;

// The one-second PowerShell fixture must not spend that budget starting Git Bash,
// forking a coprocess and converting MSYS PIDs. Only the original apphost handles it.
if (Path.GetFileName(executable) == "CodeNinja.TestScriptHost.exe")
{
    if (args is ["--sleep"])
    {
        Thread.Sleep(TimeSpan.FromSeconds(30));
        return 0;
    }

    if (args is not ["-NoProfile", "-NonInteractive", "-Command", "Wait-TestChild"]) return 2;
    Console.WriteLine("partial");
    Console.Out.Flush();
    using var sleeper = Process.Start(new ProcessStartInfo(executable, ["--sleep"]))!;
    try
    {
        File.WriteAllText("pid.tmp", sleeper.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move("pid.tmp", "pid");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        if (!sleeper.HasExited) sleeper.Kill();
        sleeper.WaitForExit();
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
    sleeper.WaitForExit();
    return sleeper.ExitCode;
}

// A renamed Windows apphost takes the place of a Unix shebang. TestScripts records
// the resolved Git Bash path in the first line; inherit stdin/stdout/stderr directly.
string bash = File.ReadLines(executable + ".sh").First()[2..];

// MSYS interprets unquoted globs and apostrophes even before Bash starts. A leading
// space forces ArgumentList to quote each word. Remove it in Bash, without eval.
var start = new ProcessStartInfo(bash, ["--noprofile", "--norc", "-c",
    "BASH_ARGV0=${0# }; set -- \"${@# }\"; source \"$0.sh\"", " " + executable]);
foreach (string arg in args) start.ArgumentList.Add(" " + arg);
start.Environment["MSYS2_ARG_CONV_EXCL"] = "*";
using var child = Process.Start(start)!;
child.WaitForExit();
return child.ExitCode;
