using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RoX.PassTesting
{
    /// <summary>The result of one child process.</summary>
    public sealed record ProcessOutcome(int ExitCode, string StandardOutput, string StandardError, bool TimedOut)
    {
        /// <summary>
        /// The command ended but a process it started still held its output open, so the
        /// output may be incomplete.
        /// </summary>
        public bool StreamsLeftOpen { get; init; }
    }

    /// <summary>
    /// Starts child processes with stdin, stdout and stderr redirected, so nothing they print
    /// reaches RoX's own stdout (which carries the JSON report in <c>--diagnostics-format json</c>).
    /// </summary>
    internal static class ProcessRunner
    {
        // MSBuildLocator sets these in a process that loaded MSBuild; a child build must find its own.
        private static readonly string[] InheritedMSBuildVariables =
        {
            "MSBUILD_EXE_PATH",
            "MSBuildExtensionsPath",
            "MSBuildSDKsPath",
            "MSBuildLoadMicrosoftTargetsReadOnly",
        };

        /// <summary>The <c>dotnet</c> host: <c>DOTNET_HOST_PATH</c> when it is set, else <c>dotnet</c> on PATH.</summary>
        public static string DotnetPath
        {
            get
            {
                var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
                return !string.IsNullOrWhiteSpace(host) && File.Exists(host) ? host : "dotnet";
            }
        }

        public static Task<ProcessOutcome> RunAsync(
            string fileName,
            IEnumerable<string> arguments,
            string workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var startInfo = CreateStartInfo(fileName, workingDirectory);
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);
            return RunAsync(startInfo, timeout, DefaultStreamGrace, cancellationToken);
        }

        /// <summary>Runs a command line through the platform shell (<c>cmd.exe /d /s /c</c> or <c>/bin/sh -c</c>).</summary>
        public static Task<ProcessOutcome> RunShellAsync(
            string commandLine,
            string workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            TimeSpan? streamGrace = null)
        {
            ProcessStartInfo startInfo;
            if (OperatingSystem.IsWindows())
            {
                startInfo = CreateStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", workingDirectory);
                // cmd /s strips the outer quotes and runs the rest verbatim.
                startInfo.Arguments = "/d /s /c \"" + commandLine + "\"";
            }
            else
            {
                startInfo = CreateStartInfo("/bin/sh", workingDirectory);
                startInfo.ArgumentList.Add("-c");
                startInfo.ArgumentList.Add(commandLine);
            }

            return RunAsync(startInfo, timeout, streamGrace ?? DefaultStreamGrace, cancellationToken);
        }

        private static ProcessStartInfo CreateStartInfo(string fileName, string workingDirectory)
        {
            var startInfo = new ProcessStartInfo(fileName)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            foreach (var name in InheritedMSBuildVariables)
                startInfo.Environment.Remove(name);
            startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            startInfo.Environment["DOTNET_NOLOGO"] = "1";
            startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
            startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";

            // Environment variables are MSBuild properties: no compiler server outlives a build
            // started by any child, including builds inside a --run command.
            startInfo.Environment["UseSharedCompilation"] = "false";
            return startInfo;
        }

        private static async Task<ProcessOutcome> RunAsync(
            ProcessStartInfo startInfo,
            TimeSpan timeout,
            TimeSpan streamGrace,
            CancellationToken cancellationToken)
        {
            using var process = new Process { StartInfo = startInfo };
            process.Start();
            process.StandardInput.Close();

            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(timeoutSource.Token);
            }
            catch (OperationCanceledException)
            {
                timedOut = !cancellationToken.IsCancellationRequested;
                Kill(process);
                if (!timedOut)
                    throw;
            }

            // The streams end only when every process holding the pipes has closed them. A
            // grandchild that outlives the command (a background server, a build server) can
            // keep them open forever, so once the command has ended the reads get a short grace.
            var streamsOpen = false;
            try
            {
                await Task.WhenAll(stdout, stderr).WaitAsync(streamGrace, cancellationToken);
            }
            catch (TimeoutException)
            {
                streamsOpen = true;
            }

            const string StillOpen = "(output was still open after the command ended; a process it started may still be running)";
            return new ProcessOutcome(
                timedOut ? -1 : process.ExitCode,
                stdout.IsCompletedSuccessfully ? stdout.Result : string.Empty,
                stderr.IsCompletedSuccessfully ? stderr.Result : StillOpen,
                timedOut)
            {
                StreamsLeftOpen = streamsOpen,
            };
        }

        /// <summary>How long output may stay open after the command ended.</summary>
        private static readonly TimeSpan DefaultStreamGrace = TimeSpan.FromSeconds(10);

        private static void Kill(Process process)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is InvalidOperationException
                or System.ComponentModel.Win32Exception
                or AggregateException
                or NotSupportedException)
            {
                // Already exited, or part of the tree could not be stopped; the caller reports a timeout.
            }
        }
    }
}
