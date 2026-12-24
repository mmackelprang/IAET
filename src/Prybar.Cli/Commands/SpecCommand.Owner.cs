// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Text.RegularExpressions;
using Prybar.Core.Abstractions;
using Prybar.Core.Utilities;
using Prybar.Export;
using Prybar.Projects;
using Prybar.Specification;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Commands;

/// <summary>The commands with which the owner of a program answers, decides and corrects.</summary>
internal static partial class SpecCommand
{
    private const string StoredAsGiven = "Stored in spec/answers.json exactly as you gave it. Nothing is hidden in that file, so read it before you share it.";

    private const string CanBeFalse = "The code behind it changed, and nobody compared the text above with it yet, so it can be false.";

    private const string NotTyped = "If this is not what you typed, put it in a file and use --file.";

    /// <summary>Said about words of the owner that hold something which every output of a program would hide.</summary>
    private static IEnumerable<string> LikeACredential(TrafficRedactor redactor, string? text, string how)
    {
        if (text is not null && (Hidden(redactor, text) != text || NamesACredential(text)))
            yield return $"Warning: something in your words looks like a credential. It is stored in spec/answers.json as you typed it. Prybar hides only what it recognizes, here and in the documents, and shows the rest as you typed it. {how}";
    }

    private const int WordsAfterName = 6;

    /// <summary>
    /// Whether a word such as "password" is followed in the same sentence by something with digits and other signs, as in
    /// "the password was ...". That is too little to hide it, and enough to warn.
    /// </summary>
    private static bool NamesACredential(string text) => CredentialWord().Matches(text).Any(m =>
    {
        foreach (var word in text[(m.Index + m.Length)..].Split((char[]?)null, WordsAfterName + 2, StringSplitOptions.RemoveEmptyEntries).Take(WordsAfterName + 1))
        {
            var value = word.Trim('"', '\'', '“', '”', '„', '`', '(', ')', ',', ';', ':', '=', '.', '?');
            if (value.Length >= 4 && value.Any(char.IsAsciiDigit) && !NoValue().IsMatch(value))
                return true;
            if (word[^1] is '.' or '?' or '!')
                return false;
        }
        return false;
    });

    [GeneratedRegex(@"(?<!\p{L})(?:passwords?|passwort|passwörter|passwd|pwd|passphrases?|secrets?|api[ _-]?keys?|tokens?|kennwort|kennwörter)(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialWord();

    /// <summary>A number, a date or an id of the specification.</summary>
    [GeneratedRegex(@"\A(?:[0-9]+(?:[.,:/-][0-9]+)*%?|(?:F|FEA|REQ|DES|TST|QUE)-[0-9]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex NoValue();

    private static Option<string> ProjectOption() => new("--project") { Description = "Project name", Required = true };

    private static Option<string> TextFileOption() => new("--file") { Description = "A text file in UTF-8 with the text, instead of writing it on the command line" };

    // ── Questions ────────────────────────────────────────────────────────────

    private static Command CreateQuestionsCmd(IServiceProvider services)
    {
        var cmd = new Command("questions", "Show the open questions to the owner, most important first. It changes nothing");
        var projectOption = ProjectOption();
        var allOption = new Option<bool>("--all") { Description = "Also show the answered questions with their answers" };
        cmd.Add(projectOption);
        cmd.Add(allOption);
        cmd.SetAction(async (parseResult, ct) =>
        {
            var project = parseResult.GetRequiredValue(projectOption);
            return await RunForOwnerAsync(services, project, async directory =>
            {
                var questions = await OwnerRun.QuestionsAsync(directory, ct).ConfigureAwait(false);
                return redactor => Describe(questions, parseResult.GetValue(allOption), project, redactor);
            }).ConfigureAwait(false);
        });
        return cmd;
    }

    /// <summary>The lines to print, safe for a terminal.</summary>
    internal static IEnumerable<string> Describe(OwnerQuestions all, bool isAll, string project, TrafficRedactor redactor)
    {
        var questions = all.Questions;
        if (all.NotCompared.Count > 0)
        {
            yield return $"The code behind these changed, and nobody compared their texts with it yet, so they can be false: {Safe(redactor, string.Join(", ", all.NotCompared.Take(ShownEntries)))}{(all.NotCompared.Count > ShownEntries ? $" and {all.NotCompared.Count - ShownEntries} more" : string.Empty)}. Let the agent go first (agents/spec-writer.md), and then run this command again.";
            yield return string.Empty;
        }
        if (questions.Count == 0)
        {
            yield return "The specification has no questions.";
            foreach (var line in LookAgain().Concat(WithoutQuestion()).Concat(Left(all.Unfinished)))
                yield return line;
            yield break;
        }

        var open = questions.Where(q => q.IsOpen).ToList();
        var notKnown = questions.Where(q => !q.IsOpen && OwnerRun.SaysNotKnown(q.Answer!.Text)).Select(q => Safe(redactor, q.Question.Id)).ToList();
        yield return open.Count == 0 ? notKnown.Count == 0 ? "Every question is answered." : $"No question waits for your answer, but you do not know the answer to {string.Join(", ", notKnown)}. The documents list {(notKnown.Count == 1 ? "it" : "them")} as not known." : $"{Count(open.Count, "open question")}, most important first:";
        foreach (var asked in open)
        {
            var (question, answer, openAgain, newFacts) = asked;
            yield return string.Empty;
            foreach (var line in Heading(question))
                yield return line;
            foreach (var line in Labelled(redactor, "Why it matters: ", question.WhyItMatters).Concat(Labelled(redactor, "Proposed answer: ", question.ProposedAnswer)))
                yield return line;
            if (openAgain is null)
                continue;
            foreach (var line in Labelled(redactor, $"You answered on {Date(answer!.At)}: ", answer.Text).Concat(Labelled(redactor, string.Empty, WhyAgain(asked))))
                yield return line;
            if (newFacts.Count > 0)
                yield return $"  New behind it: {string.Join(", ", newFacts.Take(ShownEntries).Select(f => $"{Safe(redactor, f.Id)} ({Safe(redactor, f.Subject)})"))}{(newFacts.Count > ShownEntries ? $" and {newFacts.Count - ShownEntries} more" : string.Empty)}";
        }

        if (isAll && open.Count < questions.Count)
        {
            yield return string.Empty;
            yield return "Answered:";
            foreach (var (question, answer, _, _) in questions.Where(q => !q.IsOpen))
            {
                yield return string.Empty;
                foreach (var line in Heading(question).Concat(Labelled(redactor, $"You answered on {Date(answer!.At)}: ", answer.Text)))
                    yield return line;
            }
        }

        foreach (var line in LookAgain().Concat(WithoutQuestion()))
            yield return line;

        yield return string.Empty;
        yield return $"Answered: {questions.Count - open.Count} of {questions.Count}.{(isAll || open.Count == questions.Count ? string.Empty : " Show them with --all.")}";
        yield return $"{(open.Count > 0 ? "To answer" : "To change an answer")}: {AnswerCommand((open.Count > 0 ? open : questions)[0].Question.Id, project)}";
        yield return "If an answer is not what you typed, put it in a file and use --file.";
        foreach (var line in Left(all.Unfinished))
            yield return line;

        IEnumerable<string> LookAgain()
        {
            if (all.Doubts.Count == 0)
                yield break;
            yield return string.Empty;
            yield return "What you decided or corrected, and what has to be looked at again:";
            foreach (var (doubt, why) in all.Doubts)
            {
                yield return string.Empty;
                yield return $"{Safe(redactor, doubt.Entry.Id)}: {Safe(redactor, doubt.Entry.Title)}";
                foreach (var line in Labelled(redactor, doubt.Said == Correction ? "As drafted: " : string.Empty, doubt.Entry.Text).Concat(Labelled(redactor, $"Your {doubt.Said}: ", doubt.Words)).Concat(Labelled(redactor, string.Empty, why)))
                    yield return line;
                yield return doubt.Said == Correction
                    ? $"  {(doubt.IsNotCompared ? "When the agent compared it with the code, and it" : "If it")} is still right, give the same text again: prybar spec correct {Safe(redactor, doubt.Entry.Id)} \"<what is right>\" --project {InShell(project)}"
                    : $"  {(doubt.IsNotCompared ? "When the agent compared the text with the code, decide it again" : "Decide it again")}, also when it stays the same: prybar spec decide {Safe(redactor, doubt.Entry.Id)} <keep, change or drop> --project {InShell(project)}";
            }
        }

        IEnumerable<string> WithoutQuestion()
        {
            if (all.WithoutQuestion.Count == 0)
                yield break;
            yield return string.Empty;
            if (!isAll)
            {
                yield return all.WithoutQuestion.Count == 1 ? "1 answer is kept whose question no longer exists. Show it with --all." : $"{all.WithoutQuestion.Count} answers are kept whose questions no longer exist. Show them with --all.";
                yield break;
            }
            yield return "These questions no longer exist, but your answers are kept:";
            foreach (var answer in all.WithoutQuestion)
            {
                yield return string.Empty;
                var question = all.EarlierQuestions.FirstOrDefault(q => q.Id == answer.Id);
                yield return Safe(redactor, question is null ? answer.Id : $"{answer.Id}: {question.Title}");
                foreach (var line in Labelled(redactor, "It was asked: ", question?.Text).Concat(Labelled(redactor, $"You answered on {Date(answer.At)}: ", answer.Text)))
                    yield return line;
            }
        }

        IEnumerable<string> Heading(SpecEntry question)
        {
            yield return $"{Safe(redactor, question.Id)} (importance {question.Importance}): {Safe(redactor, question.Title)}";
            foreach (var line in Labelled(redactor, string.Empty, question.Text))
                yield return line;
        }
    }

    private static string WhyAgain(OwnerQuestion asked) => asked.Changed is { } changed
        ? $"{changed} Is your answer still right?"
        : $"The question is based on something else than when you answered, and no longer on {string.Join(", ", asked.Answer!.Facts.Except(asked.Question.BasedOn, StringComparer.Ordinal))}. Is your answer still right?";

    // ── Answer, correct, decide ──────────────────────────────────────────────

    private static Command CreateAnswerCmd(IServiceProvider services)
    {
        var cmd = new Command("answer", "Answer a question about the program, as its owner. An earlier answer is replaced and shown");
        var idArgument = new Argument<string?>("id") { Description = "The question, such as QUE-3", Arity = ArgumentArity.ZeroOrOne };
        var textArgument = new Argument<string?>("text") { Description = "The answer, in quotation marks", Arity = ArgumentArity.ZeroOrOne };
        var projectOption = ProjectOption();
        var fileOption = TextFileOption();
        var fromOption = new Option<string>("--from") { Description = "Another project, such as an earlier version of the program: copy its answers to questions with the same text. No answer is replaced" };
        cmd.Add(idArgument);
        cmd.Add(textArgument);
        cmd.Add(projectOption);
        cmd.Add(fileOption);
        cmd.Add(fromOption);
        cmd.SetAction(async (parseResult, ct) =>
        {
            var project = parseResult.GetRequiredValue(projectOption);
            var (id, file, from) = (parseResult.GetValue(idArgument), parseResult.GetValue(fileOption), parseResult.GetValue(fromOption));
            if (from is not null)
            {
                if (id is not null || file is not null)
                    throw new CliException("--from copies all answers that fit, so it takes no id, no text and no --file. Nothing was changed.");
                return await RunForOwnerAsync(services, project, async directory =>
                {
                    var copied = await OwnerRun.CopyAnswersAsync(directory, OtherProject(services, from), KnowledgeLock.Patience, ct).ConfigureAwait(false);
                    return redactor => Describe(copied, project, from, redactor);
                }).ConfigureAwait(false);
            }

            if (id is null)
                throw new CliException($"Name a question and its answer: {AnswerCommand("QUE-1", project)}\n`prybar spec questions` shows the open ones. Nothing was changed.");
            var text = await TextOfAsync(parseResult.GetValue(textArgument), file, ct).ConfigureAwait(false);
            return await RunForOwnerAsync(services, project, async directory =>
            {
                var result = await OwnerRun.AnswerAsync(directory, id, text, KnowledgeLock.Patience, ct).ConfigureAwait(false);
                return redactor => Describe(result, Answer, project, redactor, file is not null);
            }).ConfigureAwait(false);
        });
        return cmd;
    }

    private static Command CreateCorrectCmd(IServiceProvider services)
    {
        var cmd = new Command("correct", "Say what is right instead of the text of a feature, requirement, design entry or test. It then counts as confirmed by the owner. An earlier correction is replaced and shown");
        var idArgument = new Argument<string>("id") { Description = "The entry, such as REQ-14" };
        var textArgument = new Argument<string?>("text") { Description = "What is right, in quotation marks", Arity = ArgumentArity.ZeroOrOne };
        var projectOption = ProjectOption();
        var fileOption = TextFileOption();
        cmd.Add(idArgument);
        cmd.Add(textArgument);
        cmd.Add(projectOption);
        cmd.Add(fileOption);
        cmd.SetAction(async (parseResult, ct) =>
        {
            var project = parseResult.GetRequiredValue(projectOption);
            var file = parseResult.GetValue(fileOption);
            var text = await TextOfAsync(parseResult.GetValue(textArgument), file, ct).ConfigureAwait(false);
            return await RunForOwnerAsync(services, project, async directory =>
            {
                var result = await OwnerRun.CorrectAsync(directory, parseResult.GetRequiredValue(idArgument), text, KnowledgeLock.Patience, ct).ConfigureAwait(false);
                return redactor => Describe(result, Correction, project, redactor, file is not null);
            }).ConfigureAwait(false);
        });
        return cmd;
    }

    private static Command CreateDecideCmd(IServiceProvider services)
    {
        var cmd = new Command("decide", "Decide whether a rebuild keeps, changes or drops a requirement, or take a decision back with \"undecided\". An earlier decision is replaced and shown");
        var idArgument = new Argument<string>("id") { Description = "The requirement, such as REQ-14" };
        var decisionArgument = new Argument<string>("decision") { Description = "keep, change, drop or undecided" };
        var whyArgument = new Argument<string?>("why") { Description = "The reason, in quotation marks", Arity = ArgumentArity.ZeroOrOne };
        var projectOption = ProjectOption();
        var fileOption = TextFileOption();
        cmd.Add(idArgument);
        cmd.Add(decisionArgument);
        cmd.Add(whyArgument);
        cmd.Add(projectOption);
        cmd.Add(fileOption);
        cmd.SetAction(async (parseResult, ct) =>
        {
            var given = parseResult.GetRequiredValue(decisionArgument).Trim();
            if (Enum.GetValues<RebuildDecision>().Where(d => NameOf(d).Equals(given, StringComparison.OrdinalIgnoreCase)).ToList() is not [var decision])
                throw new CliException("After the id comes keep, change or drop, and then the reason in quotation marks. \"undecided\" takes a decision back. Nothing was changed.");
            var (why, file) = (parseResult.GetValue(whyArgument), parseResult.GetValue(fileOption));
            if (why is not null || file is not null)
                why = await TextOfAsync(why, file, ct).ConfigureAwait(false);
            return await RunForOwnerAsync(services, parseResult.GetRequiredValue(projectOption), async directory =>
            {
                var result = await OwnerRun.DecideAsync(directory, parseResult.GetRequiredValue(idArgument), decision, why, KnowledgeLock.Patience, ct).ConfigureAwait(false);
                return redactor => Describe(result, redactor, file is not null);
            }).ConfigureAwait(false);
        });
        return cmd;
    }

    internal const string Answer = "answer";
    internal const string Correction = "correction";

    /// <summary>The lines to print for an answer or a correction, safe for a terminal.</summary>
    internal static IEnumerable<string> Describe(OwnerResult<OwnerAnswer> result, string what, string project, TrafficRedactor redactor, bool isFromFile = false)
    {
        // The whole entry: a draft can have changed its text under the same id since the owner read it.
        foreach (var line in Heading(result.Entry, redactor).Concat(Labelled(redactor, $"Your {what}: ", result.Now.Text)))
            yield return line;
        if (!isFromFile)
            yield return NotTyped;
        if (result.IsChanged)
        {
            yield return StoredAsGiven;
            foreach (var line in LikeACredential(redactor, result.Now.Text, $"If it is one, give the {what} again without it. That replaces this one."))
                yield return line;
            foreach (var earlier in result.Earlier)
            {
                if (earlier.Text == result.Now.Text)
                {
                    if (!result.IsNotCompared)
                        yield return $"Your {what} is confirmed for the current version of the program.";
                    continue;
                }
                foreach (var line in Replaced(redactor, $"It replaces your {what} from {Date(earlier.At)}, which is not stored any more:", earlier.Text))
                    yield return line;
            }
        }
        else
        {
            yield return $"Nothing was changed: you gave this {what} on {Date(result.Now.At)}.";
        }
        if (result.IsNotCompared)
            yield return $"{CanBeFalse} {(what == Correction ? "Your correction stays as you gave it, and nobody compared it with the changed code either. " : "")}Let the agent go first: it compares the text (agents/spec-writer.md).{(what == Correction ? " When the code says something else than you, it asks you a question." : "")}";
        if (result.Entry.Kind == EntryKind.Test)
            yield return "Given, when and then stay as they were drafted. Your correction does not confirm them.";
        foreach (var line in Left(result.Unfinished))
            yield return line;
        if (what == Answer && OwnerRun.SaysNotKnown(result.Now.Text))
            yield return "The documents list this question as answered with \"not known\".";
        if (what == Answer && result.IsChanged)
            yield return result.OpenQuestions == 0 ? "No question waits for your answer any more." : $"Next: prybar spec questions --project {InShell(project)} ({Count(result.OpenQuestions, "open question")})";
    }

    /// <summary>The lines to print for a decision, safe for a terminal.</summary>
    internal static IEnumerable<string> Describe(OwnerResult<OwnerDecision> result, TrafficRedactor redactor, bool isFromFile = false)
    {
        yield return $"{Safe(redactor, result.Entry.Id)}: {Safe(redactor, result.Entry.Title)}";
        foreach (var line in Labelled(redactor, result.OwnerText is null ? string.Empty : "As you corrected it: ", result.OwnerText ?? result.Entry.Text))
            yield return line;
        yield return $"  Your decision: {NameOf(result.Now.Decision)}";
        foreach (var line in Labelled(redactor, "Reason: ", result.Now.Why))
            yield return line;
        if (result.Now.Why is not null && !isFromFile)
            yield return NotTyped;

        var isTakenBack = result.Now.Decision == RebuildDecision.Undecided;
        if (!result.IsChanged)
            yield return isTakenBack ? "Nothing was changed: there was no decision." : $"Nothing was changed: you decided this on {Date(result.Now.At)}.";
        else if (!isTakenBack)
            yield return StoredAsGiven;
        if (result.IsChanged)
        {
            foreach (var line in LikeACredential(redactor, result.Now.Why, "If it is one, decide again with a reason without it. That replaces this one."))
                yield return line;
        }
        foreach (var earlier in result.Earlier)
        {
            if ((earlier.Decision, earlier.Why) == (result.Now.Decision, result.Now.Why))
            {
                if (!result.IsNotCompared)
                    yield return "Your decision is confirmed for the current version of the program.";
                continue;
            }
            var title = isTakenBack ? $"Your decision from {Date(earlier.At)} was taken back and is not stored any more:" : $"It replaces your decision from {Date(earlier.At)}, which is not stored any more:";
            foreach (var line in Replaced(redactor, title, earlier.Why is null ? NameOf(earlier.Decision) : $"{NameOf(earlier.Decision)}, because: {earlier.Why}"))
                yield return line;
        }
        if (result.IsNotCompared && !isTakenBack)
            yield return $"{CanBeFalse} Your decision says what you want, and not that the text is true. Let the agent go first: it compares the text (agents/spec-writer.md). When it changes the text, you are asked again.";
        foreach (var line in Left(result.Unfinished))
            yield return line;
    }

    /// <summary>The lines to print for copied answers, safe for a terminal.</summary>
    internal static IEnumerable<string> Describe(CopiedAnswers result, string project, string from, TrafficRedactor redactor)
    {
        yield return $"Copied {Count(result.Copied.Count, "answer")} from {Safe(redactor, from)}.{(result.Copied.Count == 0 ? string.Empty : " They were given about another program, so read whether each one fits here:")}";
        foreach (var (question, answer) in result.Copied)
        {
            yield return string.Empty;
            foreach (var line in Heading(question, redactor).Concat(Labelled(redactor, $"You answered on {Date(answer.At)}: ", answer.Text)))
                yield return line;
        }
        if (result.Copied.Count > 0)
        {
            yield return string.Empty;
            yield return StoredAsGiven;
            foreach (var line in LikeACredential(redactor, string.Join('\n', result.Copied.Select(c => c.Answer.Text)), "If it is one, answer that question again without it. That replaces the answer."))
                yield return line;
            yield return $"To correct one: {AnswerCommand(result.Copied[0].Question.Id, project)}";
        }
        if (result.NotComparable.Count > 0)
        {
            yield return string.Empty;
            yield return "Not copied, because these questions have an id or a hidden value (also shown as 0) in them. The same words can mean something else in the other project, so answer them here:";
            foreach (var question in result.NotComparable)
            {
                yield return string.Empty;
                foreach (var line in Heading(question, redactor))
                    yield return line;
            }
            yield return string.Empty;
            yield return $"To answer: {AnswerCommand(result.NotComparable[0].Id, project)}";
        }
        foreach (var (reason, ids) in new[]
        {
            ("these questions have an answer here", result.AlreadyAnswered),
            ("the other project has different answers to the text of these questions", result.Contradicting),
            ("these questions of the other project are open again there", result.OpenThere),
            ("no question here has the text of these questions of the other project", result.NotAskedHere),
            ("the questions of these answers of the other project no longer exist there", result.WithoutQuestion),
        })
        {
            if (ids.Count > 0)
                yield return $"Not copied, because {reason}: {Safe(redactor, string.Join(", ", ids.Take(ShownEntries)))}{(ids.Count > ShownEntries ? $" and {ids.Count - ShownEntries} more" : string.Empty)}";
        }
        foreach (var line in Left(result.Unfinished))
            yield return line;
    }

    // ── Words that did not arrive ────────────────────────────────────────────

    private static string? TextOf(ParseResult parsed) => (parsed.CommandResult.Parent as CommandResult)?.Command.Name != "spec" ? null : parsed.CommandResult.Command.Name switch
    {
        "answer" => Answer,
        "correct" => Correction,
        "decide" => "reason",
        _ => null,
    };

    /// <summary>What to print instead of running the command, when a text without quotation marks came as many arguments. The words are not repeated.</summary>
    internal static string? SplitWords(ParseResult parsed)
    {
        if (TextOf(parsed) is not { } what)
            return null;
        if (LikelyOption(parsed) is var (given, meant))
            return $"There is no option {given}. Did you mean {meant}? If {given} belongs to your {what}, put the {what} in a file and use --file. Nothing was changed.";
        if (parsed.UnmatchedTokens.Count == 0)
            return null;
        var others = parsed.Errors.Select(e => e.Message).Where(m => !parsed.UnmatchedTokens.Any(t => m.Contains($"'{t}'", StringComparison.Ordinal)));
        return string.Join('\n', [.. others, $"Put the whole {what} in quotation marks, or put it in a file and use --file. Nothing was changed."]);
    }

    /// <summary>A word that looks like an option of the command with a typing error, and that option. It can stand where the command takes a text.</summary>
    private static (string Given, string Meant)? LikelyOption(ParseResult parsed)
    {
        var texts = parsed.CommandResult.Command.Arguments.SelectMany(a => parsed.GetResult(a)?.Tokens ?? []).Select(t => t.Value).Where(t => !t.Any(char.IsWhiteSpace));
        foreach (var given in parsed.UnmatchedTokens.Concat(texts).Where(t => t.StartsWith("--", StringComparison.Ordinal)).Select(t => t.Split('=', ':')[0]))
        {
            // The beginning of an option counts more than a similar one: --proj is --project and not --from.
            var (meant, distance) = parsed.CommandResult.Command.Options
                .Select(o => (o.Name, given.Length > 4 && o.Name.StartsWith(given, StringComparison.OrdinalIgnoreCase) ? 0 : Distance(given.ToUpperInvariant(), o.Name.ToUpperInvariant())))
                .MinBy(o => o.Item2);
            if (distance <= 2)
                return (given, meant);
        }
        return null;
    }

    /// <summary>How many letters have to be added, left out or changed to make one word of the other.</summary>
    private static int Distance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 2)
            return int.MaxValue;
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var above = row[0]++;
            for (var j = 1; j <= b.Length; j++)
                (above, row[j]) = (row[j], Math.Min(Math.Min(row[j], row[j - 1]) + 1, above + (a[i - 1] == b[j - 1] ? 0 : 1)));
        }
        return row[^1];
    }

    /// <summary>What to print after the command line was not run, although it names an entry: an answer can be "-?", which asks for help.</summary>
    internal static string? NotStored(ParseResult parsed)
    {
        if (TextOf(parsed) is not { } what || parsed.Action == parsed.CommandResult.Command.Action
            || parsed.CommandResult.Command.Arguments.First() is var id && parsed.GetResult(id) is not { Tokens.Count: > 0 })
            return null;
        return parsed.Action is HelpAction ? $"Nothing was stored. If the {what} is only a sign such as -h or -?, put it in a file and use --file." : "Nothing was changed.";
    }

    // ── Shared ───────────────────────────────────────────────────────────────

    /// <summary>What hides credentials is prepared first, so that nothing is stored that cannot be shown afterwards.</summary>
    private static async Task<int> RunForOwnerAsync(IServiceProvider services, string project, Func<string, Task<Func<TrafficRedactor, IEnumerable<string>>>> run)
    {
        using var scope = services.CreateScope();
        var redactor = await ExportCommand.CreateRedactorForFilesAsync(scope.ServiceProvider).ConfigureAwait(false);
        Func<TrafficRedactor, IEnumerable<string>> describe;
        try
        {
            describe = await run(scope.ServiceProvider.GetRequiredService<IProjectStore>().GetProjectDirectory(project)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Saving is the last thing that a run does with files.
            throw Unchanged(ex);
        }
        foreach (var line in describe(redactor))
            Console.WriteLine(line);
        return 0;
    }

    /// <summary>The runner checks only the project that is named with <c>--project</c>.</summary>
    private static string OtherProject(IServiceProvider services, string name)
    {
        if (!ProjectNames.IsValid(name))
            throw new CliException($"Invalid project name after --from. {ProjectNames.Rule} Nothing was changed.");
        var directory = services.GetRequiredService<IProjectStore>().GetProjectDirectory(name);
        return File.Exists(Path.Combine(directory, "project.json")) ? directory : throw new CliException($"{MissingProject.Describe(directory, name)} `prybar project list` shows the projects here. Nothing was changed.");
    }

    private static CliException Unchanged(Exception ex) => new(ex.Message.EndsWith("Nothing was changed.", StringComparison.Ordinal) ? ex.Message : $"{ex.Message} Nothing was changed.", ex);

    private static async Task<string> ReadTextAsync(string path, CancellationToken ct)
    {
        if (Directory.Exists(path))
            throw new CliException($"{path} is a folder and not a text file. Nothing was changed.");
        try
        {
            return await OwnerRun.ReadTextAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Unchanged(ex);
        }
    }

    private static async Task<string> TextOfAsync(string? text, string? file, CancellationToken ct) => (text, file) switch
    {
        (not null, not null) => throw new CliException("Give the text or --file, not both. Nothing was changed."),
        (null, null) => throw new CliException("The text is missing. Write it in quotation marks after the id, or name a text file with --file. Nothing was changed."),
        (null, { } path) => await ReadTextAsync(path, ct).ConfigureAwait(false),
        ({ } given, null) => given,
    };

    private static string AnswerCommand(string id, string project) => $"prybar spec answer {id} \"<your answer>\" --project {InShell(project)}";

    private static string InShell(string project) => project.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.') ? project : $"\"{project}\"";

    private static string Date(DateTimeOffset at) => at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The entry as it was drafted.</summary>
    private static IEnumerable<string> Heading(SpecEntry entry, TrafficRedactor redactor) =>
    [
        $"{Safe(redactor, entry.Id)}: {Safe(redactor, entry.Title)}", .. Labelled(redactor, string.Empty, entry.Text),
        .. Labelled(redactor, "Given: ", entry.Given), .. Labelled(redactor, "When: ", entry.When), .. Labelled(redactor, "Then: ", entry.Then),
    ];

    private static IEnumerable<string> Left(IReadOnlyList<string> files) => files.Select(f =>
        $"A run was ended while it saved words of the owner, and spec/{f} can hold some that are stored nowhere else. Compare it with spec/answers.json, and delete it when nothing is missing.");

    private static string NameOf(RebuildDecision decision) => decision switch
    {
        RebuildDecision.Keep => "keep",
        RebuildDecision.Change => "change",
        RebuildDecision.Drop => "drop",
        _ => "undecided",
    };

    /// <summary>In full, so that a replacement by accident can be undone by hand.</summary>
    private static IEnumerable<string> Replaced(TrafficRedactor redactor, string title, string text)
    {
        yield return title;
        foreach (var line in Labelled(redactor, string.Empty, text))
            yield return line;
        if (Hidden(redactor, text) != text)
            yield return "Of it, what looks like a credential is not shown here.";
    }

    /// <summary>Text with its line breaks. Every line is indented, so that none can pass for a line of Prybar.</summary>
    private static IEnumerable<string> Labelled(TrafficRedactor redactor, string label, string? text) => string.IsNullOrWhiteSpace(text) ? []
        : TerminalText.Escape(Hidden(redactor, text), keepLines: true).TrimEnd('\n').Split('\n').Select((line, i) => $"  {(i == 0 ? label : label.Length == 0 ? "" : "  ")}{line}");

    private static string Hidden(TrafficRedactor redactor, string text) => redactor.RedactFound("name", redactor.RedactFound("note", text));
}
