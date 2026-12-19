using System.Diagnostics;

namespace IIGO.Linux.Services
{
    /// <summary>What a command printed and how it ended</summary>
    public sealed record CommandResult(int ExitCode, string Output, string Error, bool TimedOut = false)
    {
        public bool Succeeded => ExitCode == 0 && !TimedOut;
    }

    /// <summary>
    /// Runs programs such as systemctl. Arguments go one by one, never through a shell, so a value can't add a command.
    /// Tests replace it with a fake.
    /// </summary>
    public interface ICommandRunner
    {
        Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan? timeout = null, CancellationToken cancellationToken = default);
    }

    public sealed class CommandRunner : ICommandRunner
    {
        static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

        public async Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            var start = new ProcessStartInfo(fileName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            // Output in English and in a stable format, whatever the server's language
            start.Environment["LC_ALL"] = "C";

            using var process = new Process { StartInfo = start };
            process.Start();
            process.StandardInput.Close();

            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);

            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timer.CancelAfter(timeout ?? DefaultTimeout);
            try
            {
                await process.WaitForExitAsync(timer.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return new CommandResult(-1, await output, await error, TimedOut: true);
            }

            return new CommandResult(process.ExitCode, await output, await error);
        }
    }
}
