using System.Diagnostics;

var dir = Path.Combine(AppContext.BaseDirectory, "app");
var exe = Path.Combine(dir, "SqueezeBar.exe");
if (!File.Exists(exe)) return 1;

var psi = new ProcessStartInfo(exe) { WorkingDirectory = dir };
foreach (var arg in args)
{
    // Resolve relative file paths against the caller's working directory before switching CWD to app\.
    psi.ArgumentList.Add(!arg.StartsWith("--") && (File.Exists(arg) || Directory.Exists(arg))
        ? Path.GetFullPath(arg)
        : arg);
}
using var process = Process.Start(psi);
return 0;
