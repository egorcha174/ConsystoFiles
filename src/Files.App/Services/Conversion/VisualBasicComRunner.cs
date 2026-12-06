// Copyright (c) Consysto
// Licensed under the MIT License.

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Files.App.Services.Conversion;

internal static class VisualBasicComRunner
{
    public static async Task RunAsync(string script, string timeoutMessage, CancellationToken cancellationToken)
    {
        var cscriptPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cscript.exe");
        if (!File.Exists(cscriptPath))
            throw new FileNotFoundException("Windows Script Host (cscript.exe) was not found.", cscriptPath);

        var scriptPath = Path.Combine(Path.GetTempPath(), $"Consysto-{Guid.NewGuid():N}.vbs");
        var ownedProcessMarkerPath = Path.Combine(Path.GetTempPath(), $"Consysto-Corel-{Guid.NewGuid():N}.pid");

        try
        {
            script = AddOwnedCorelProcessTracking(script, ownedProcessMarkerPath);
            await File.WriteAllTextAsync(scriptPath, script, Encoding.Unicode, cancellationToken);

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = cscriptPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            };
            process.StartInfo.ArgumentList.Add("//nologo");
            process.StartInfo.ArgumentList.Add(scriptPath);

            if (!process.Start())
                throw new InvalidOperationException("Could not start the CorelDRAW conversion process.");

            var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException(timeoutMessage);
            }

            var output = await standardOutput;
            var error = await standardError;
            if (process.ExitCode != 0)
            {
                var details = string.IsNullOrWhiteSpace(output) ? error : output;
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(details)
                    ? $"CorelDRAW conversion failed (exit code {process.ExitCode})."
                    : details.Trim());
            }
        }
        finally
        {
            StopOwnedCorelProcess(ownedProcessMarkerPath);
            TryDeleteFile(ownedProcessMarkerPath);
            TryDeleteFile(scriptPath);
        }
    }

    private static string AddOwnedCorelProcessTracking(string script, string markerPath)
    {
        const string createCorel = "Set corel = CreateObject(\"CorelDRAW.Application\")";
        const string createCorelErrorCheck = "If Err.Number <> 0 Then Fail \"Could not start CorelDRAW\"";
        if (!script.Contains(createCorel, StringComparison.Ordinal)
            || !script.Contains(createCorelErrorCheck, StringComparison.Ordinal))
            return script;

        script = new Regex(@"Dim corel,").Replace(script, "Dim markerWmi, markerBefore, markerProcess, markerFso, markerFile, corel,", 1);
        const string beforeCreate = """
            Set markerWmi = Nothing
            Set markerBefore = Nothing
            Err.Clear
            Set markerWmi = GetObject("winmgmts:\\.\root\cimv2")
            If Err.Number = 0 Then
                Set markerBefore = CreateObject("Scripting.Dictionary")
                If Err.Number = 0 Then
                    For Each markerProcess In markerWmi.ExecQuery("SELECT ProcessId FROM Win32_Process WHERE Name='CorelDRW.exe'")
                        markerBefore.Add CStr(markerProcess.ProcessId), True
                    Next
                End If
            End If
            Err.Clear
            """;
        var markerLiteral = "\"" + markerPath.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        var afterCreate = $$"""
            If Not (markerWmi Is Nothing) And Not (markerBefore Is Nothing) Then
                For Each markerProcess In markerWmi.ExecQuery("SELECT ProcessId, CreationDate, CommandLine FROM Win32_Process WHERE Name='CorelDRW.exe'")
                    If Not markerBefore.Exists(CStr(markerProcess.ProcessId)) Then
                        If Not IsNull(markerProcess.CommandLine) Then
                            If InStr(1, markerProcess.CommandLine, "/Automation", vbTextCompare) > 0 Or InStr(1, markerProcess.CommandLine, "-Embedding", vbTextCompare) > 0 Then
                                Set markerFso = CreateObject("Scripting.FileSystemObject")
                                Set markerFile = markerFso.CreateTextFile({{markerLiteral}}, True)
                                markerFile.Write CStr(markerProcess.ProcessId) & "|" & CStr(markerProcess.CreationDate)
                                markerFile.Close
                                Exit For
                            End If
                        End If
                    End If
                Next
            End If
            Err.Clear
            """;

        script = script.Replace(createCorel, beforeCreate + Environment.NewLine + createCorel, StringComparison.Ordinal);
        script = script.Replace(createCorelErrorCheck, createCorelErrorCheck + Environment.NewLine + afterCreate, StringComparison.Ordinal);
        return script;
    }

    private static void StopOwnedCorelProcess(string markerPath)
    {
        if (!File.Exists(markerPath))
            return;

        try
        {
            var marker = File.ReadAllText(markerPath).Trim().Split('|');
            if (marker.Length != 2 || !int.TryParse(marker[0], out var processId))
                return;

            var expectedStartTime = ParseWmiCreationTime(marker[1]);
            using var process = Process.GetProcessById(processId);
            if (!string.Equals(process.ProcessName, "CorelDRW", StringComparison.OrdinalIgnoreCase))
                return;

            var executablePath = process.MainModule?.FileName;
            if (!string.Equals(Path.GetFileName(executablePath), "CorelDRW.exe", StringComparison.OrdinalIgnoreCase)
                || Math.Abs((process.StartTime.ToUniversalTime() - expectedStartTime).TotalSeconds) > 5)
                return;

            if (!process.HasExited)
            {
                process.Kill();
                process.WaitForExit(10000);
            }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        catch (IOException) { }
        catch (FormatException) { }
        catch (OverflowException) { }
    }

    private static DateTime ParseWmiCreationTime(string value)
    {
        var match = Regex.Match(value, @"^(?<date>\d{14})\.(?<fraction>\d{1,6})(?<offset>[+-]\d{3})$");
        if (!match.Success)
            throw new FormatException("Invalid WMI process creation timestamp.");

        var localTime = DateTime.ParseExact(match.Groups["date"].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var microseconds = int.Parse(match.Groups["fraction"].Value.PadRight(6, '0'), CultureInfo.InvariantCulture);
        var offsetMinutes = int.Parse(match.Groups["offset"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        return new DateTimeOffset(localTime.AddTicks(microseconds * 10L), TimeSpan.FromMinutes(offsetMinutes)).UtcDateTime;
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}