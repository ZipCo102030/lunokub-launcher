using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal static class JavaRuntime
{
    public static bool IsJavaPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return false;

        string fileName = Path.GetFileName(path);
        return fileName.Equals("java.exe", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("javaw.exe", StringComparison.OrdinalIgnoreCase);
    }

    public static string? Find() => Candidates(null).FirstOrDefault();

    public static async Task<string?> FindForGameAsync(string component, int requiredMajor, CancellationToken token)
    {
        foreach (string executable in Candidates(component).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var result = await CheckAsync(executable, token);
            if (result.Success && result.Major == requiredMajor && result.Is64Bit)
                return executable;
        }
        return null;
    }

    private static IEnumerable<string> Candidates(string? component)
    {
        if (!string.IsNullOrEmpty(component))
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var bundled = new List<string>
            {
                Path.Combine(roaming, ".minecraft", "runtime", component, "windows-x64", component, "bin", "java.exe"),
                Path.Combine(roaming, ".minecraft", "runtime", component, "windows-x64", "bin", "java.exe")
            };
            foreach (string launcher in new[] { "PrismLauncher", "ElyPrismLauncher", "PineconeMC" })
                bundled.Add(Path.Combine(roaming, launcher, "java", component, "bin", "java.exe"));
            foreach (string executable in bundled.Where(File.Exists))
                yield return executable;
        }

        string? javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            string executable = Path.Combine(javaHome.Trim().Trim('"'), "bin", "java.exe");
            if (IsJavaPath(executable) && File.Exists(executable))
                yield return executable;
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (string vendor in new[] { "Java", "Eclipse Adoptium", "Microsoft" })
        {
            string root = Path.Combine(programFiles, vendor);
            if (!Directory.Exists(root))
                continue;

            var installations = Directory.EnumerateDirectories(root, "*", new EnumerationOptions { IgnoreInaccessible = true })
                .Where(path => Path.GetFileName(path).StartsWith("jdk-", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(path).StartsWith("jre", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
            foreach (string directory in installations)
            {
                string executable = Path.Combine(directory, "bin", "java.exe");
                if (File.Exists(executable))
                    yield return executable;
            }
        }

        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string directory = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
            if (!Path.IsPathFullyQualified(directory))
                continue;

            string executable = Path.Combine(directory, "java.exe");
            if (File.Exists(executable))
                yield return executable;
        }
    }

    public static async Task<(string Message, bool Success, int? Major, bool Is64Bit)> CheckAsync(
        string path, CancellationToken cancellation = default)
    {
        if (!IsJavaPath(path) || !File.Exists(path))
            return ("Укажите существующий файл java.exe или javaw.exe.", false, null, false);

        string consoleJava = Path.Combine(Path.GetDirectoryName(path)!, "java.exe");
        using var java = new Process
        {
            StartInfo = new ProcessStartInfo(File.Exists(consoleJava) ? consoleJava : path, "-version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            }
        };
        try
        {
            java.Start();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            var outputTask = java.StandardOutput.ReadToEndAsync(timeout.Token);
            var errorsTask = java.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await Task.WhenAll(java.WaitForExitAsync(timeout.Token), outputTask, errorsTask);
            }
            catch (OperationCanceledException)
            {
                if (!java.HasExited)
                {
                    try { java.Kill(); }
                    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    try { await java.WaitForExitAsync(); }
                    catch (InvalidOperationException) { }
                }
                cancellation.ThrowIfCancellationRequested();
                return ("Java не ответила за 6 секунд.", false, null, false);
            }

            string report = (errorsTask.Result + "\n" + outputTask.Result).Trim();
            string version = report.Split('\n')[0].Trim();
            Match match = Regex.Match(report, @"(?im)^(?:openjdk|java) (?:version )?""?(?:1\.)?(\d+)");
            int? major = match.Success && int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out int number) ? number : null;
            bool is64Bit = report.Contains("64-Bit", StringComparison.OrdinalIgnoreCase);
            if (java.ExitCode != 0)
                return ($"Java завершилась с кодом {java.ExitCode}. {version}".TrimEnd(), false, null, false);
            return string.IsNullOrWhiteSpace(version)
                ? ("Java запускается. Версию определить не удалось.", true, null, is64Bit)
                : ($"Java запускается. {version}", true, major, is64Bit);
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException)
        {
            return ($"Не удалось проверить Java. {error.Message}", false, null, false);
        }
    }
}
