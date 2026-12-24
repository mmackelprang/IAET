using System.CommandLine;
using System.CommandLine.Parsing;
using System.Net;
using Prybar.Cli.Commands;
using Prybar.Core.Abstractions;
using Prybar.Core.Utilities;
using Prybar.Crawler;
using Prybar.Projects;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using SQLitePCL;

namespace Prybar.Cli;

/// <summary>Runs a command line: checks the project it names, and turns expected errors into one line and exit code 1.</summary>
internal static class CliRunner
{
    internal static InvocationConfiguration ConfigurationFor(ParseResult parsed)
    {
        var configuration = new InvocationConfiguration { EnableDefaultExceptionHandler = false };
        if (parsed.CommandResult.Command is SelfStoppingCommand)
            configuration.ProcessTerminationTimeout = Timeout.InfiniteTimeSpan;
        return configuration;
    }

    internal static async Task<int> RunAsync(RootCommand root, IReadOnlyList<string> args, IProjectStore projects, TextWriter error)
    {
        // The owner of a program writes sentences here. "@home" is one, and not the name of a file with more arguments.
        var parsed = root.Parse(args, args is ["spec", ..] ? new ParserConfiguration { ResponseFileTokenReplacer = null } : null);
        try
        {
            // Not for parse errors and --help, which have their own actions.
            if (parsed.Action == parsed.CommandResult.Command.Action)
                CheckProject(parsed, projects);

            if (SpecCommand.SplitWords(parsed) is { } split)
                throw new CliException(split);
            var exit = await parsed.InvokeAsync(ConfigurationFor(parsed)).ConfigureAwait(false);
            if (SpecCommand.NotStored(parsed) is not { } notStored)
                return exit;
            await error.WriteLineAsync(notStored).ConfigureAwait(false);
            return 1;
        }
        catch (OperationCanceledException ex) when (ex.InnerException is not TimeoutException)
        {
            return 1;
        }
#pragma warning disable CA1031 // The last stop before the process ends; anything unexpected is printed in full.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var expected = Describe(ex);
            await error.WriteLineAsync(expected is not null ? $"Error: {TerminalText.Escape(expected, keepLines: true)}" : $"Unexpected error: {ex}").ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>
    /// The message for errors caused by input, files, ports or the network. Null for everything else, which is a defect
    /// in Prybar and needs its stack trace.
    /// </summary>
    internal static string? Describe(Exception ex) => ex switch
    {
        CliException or NavigationFailedException or InvalidDataException => ex.Message,
        IOException or UnauthorizedAccessException or HttpListenerException => ex.Message,
        HttpRequestException => $"The request failed: {ex.Message}",
        // HttpClient reports its timeout as a cancellation.
        TimeoutException or OperationCanceledException { InnerException: TimeoutException } => $"Timed out: {ex.Message.Split('\n')[0].Trim()}",
        DbUpdateException { InnerException: SqliteException inner } => Describe(inner),
        // Only what the file or its use by another program causes. A wrong query is a defect.
        SqliteException { SqliteErrorCode: raw.SQLITE_NOTADB or raw.SQLITE_CORRUPT or raw.SQLITE_CANTOPEN or raw.SQLITE_READONLY
            or raw.SQLITE_BUSY or raw.SQLITE_LOCKED or raw.SQLITE_FULL or raw.SQLITE_IOERR } =>
            $"The catalog database cannot be used: {ex.Message}",
        // Not every PlaywrightException: a mistake in our own calls is one too.
        PlaywrightException when ex.Message.Contains("Executable doesn't exist", StringComparison.Ordinal) =>
            "The Playwright browser is not installed. Run 'prybar doctor' to see how to install it.",
        _ => null,
    };

    /// <summary>
    /// Every command that takes a project gets the same checks here: the name cannot leave the projects folder, and the
    /// project exists.
    /// </summary>
    private static void CheckProject(ParseResult parsed, IProjectStore projects)
    {
        var command = parsed.CommandResult.Command;
        var group = (parsed.CommandResult.Parent as CommandResult)?.Command.Name;
        var optionName = group == "project" ? "--name" : "--project";
        if (command.Options.FirstOrDefault(o => o.Name == optionName) is not Option<string> option
            || parsed.GetResult(option) is null
            || parsed.GetValue(option) is not { } name)
            return;

        if (!ProjectNames.IsValid(name))
            throw new CliException($"Invalid project name '{name}'. {ProjectNames.Rule}");

        var mayBeNew = group == "project" && command.Name == "create";
        if (!mayBeNew && !File.Exists(Path.Combine(projects.GetProjectDirectory(name), "project.json")))
            throw new CliException($"{MissingProject.Describe(projects.GetProjectDirectory(name), name)} To create a new project here: prybar project create --name {name} --url <target-url>");
    }
}
