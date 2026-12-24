// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using Prybar.Core.Abstractions;
using Prybar.Core.Utilities;
using Prybar.Specification;
using Prybar.Specification.Documents;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Commands;

// `prybar export spec`: the documents for the owner. It is here because it checks the specification in the same way.
internal static partial class SpecCommand
{
    internal static Command CreateExportCmd(IServiceProvider services)
    {
        var exportCmd = new Command("spec", "Write prd.md, design.md, test-plan.md and questions.md from the specification of a program to the project's output directory. Refused while 'prybar spec check' finds errors");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var draftOption = new Option<bool>("--draft") { Description = "Write the documents although there are errors. Each one says so at the top" };
        exportCmd.Add(projectOption);
        exportCmd.Add(draftOption);
        exportCmd.SetAction(async (parseResult, ct) =>
        {
            try
            {
                return await ExportAsync(services, parseResult.GetRequiredValue(projectOption), parseResult.GetValue(draftOption), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await Console.Error.WriteLineAsync("Stopped. No document was changed.").ConfigureAwait(false);
                throw;
            }
        });
        return exportCmd;
    }

    private static async Task<int> ExportAsync(IServiceProvider services, string project, bool isDraft, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var projectStore = scope.ServiceProvider.GetRequiredService<IProjectStore>();
        var config = await projectStore.LoadAsync(project, ct).ConfigureAwait(false) ?? throw new CliException($"Project '{project}' not found.");
        var projectDir = projectStore.GetProjectDirectory(project);
        var redactor = await ExportCommand.CreateRedactorForFilesAsync(scope.ServiceProvider).ConfigureAwait(false);

        var (spec, answers, problems, knowledge) = await ReadCheckedAsync(projectDir, false, ct).ConfigureAwait(false);
        var errors = problems.Where(p => p.IsError).ToList();
        if (errors.Count > 0 && !isDraft)
            throw new CliException($"The specification has {Count(errors.Count, "error")}, so no document was written. Correct them, or add --draft to write the documents anyway:\n{string.Join('\n', Lines(errors))}");

        var documents = SpecDocuments.Generate(new DocumentInput(config.DisplayName, spec, EffectiveSpec.Build(spec, answers), knowledge) { Problems = errors.Count, Project = project, EarlierQuestions = EffectiveSpec.EarlierQuestions(spec, answers) }, redactor);
        var folder = Path.Combine(projectDir, "output");
        try
        {
            Directory.CreateDirectory(folder);
            await AtomicFile.WriteAllTextsAsync([.. documents.Select(d => (Path.Combine(folder, d.Name), d.Content))], ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"The documents could not be written. {ex.Message}", ex);
        }

        foreach (var isError in (bool[])[true, false])
        {
            var some = problems.Where(p => p.IsError == isError).ToList();
            if (some.Count == 0)
                continue;
            await Console.Error.WriteLineAsync(isError ? $"NOT CHECKED: the documents were written although the specification has {Count(some.Count, "error")}:" : $"{Count(some.Count, "warning")}:").ConfigureAwait(false);
            foreach (var line in Lines(some))
                await Console.Error.WriteLineAsync(line).ConfigureAwait(false);
        }
        Console.WriteLine($"Written to {folder}:");
        foreach (var (name, _) in documents)
            Console.WriteLine($"  {name}");
        Console.WriteLine(ExportCommand.DescribeRedaction(string.Concat(documents.Select(d => d.Content)), redactor));
        return 0;

        IEnumerable<string> Lines(IReadOnlyList<CheckProblem> some) => DescribeProblems(some, redactor);
    }
}
