using System.Globalization;

namespace Prybar.Specification;

/// <summary>
/// Gives out ids that no fact, entry or retired id of a specification has, whatever its <see cref="AppSpec.LastIds"/> says.
/// The answers count too: they outlive a deleted specification, and a new question must not take over an old answer.
/// </summary>
internal sealed class SpecIds
{
    private readonly Dictionary<string, int> _last;

    public SpecIds(AppSpec spec, OwnerAnswers answers)
    {
        _last = new Dictionary<string, int>(spec.LastIds, StringComparer.Ordinal);
        var said = answers.Answers.Concat(answers.Corrections).ToList();
        IEnumerable<string> used =
        [
            .. spec.Facts.Select(f => f.Id), .. spec.Entries.Select(e => e.Id), .. spec.Retired,
            .. said.Select(a => a.Id), .. said.SelectMany(a => a.Facts), .. answers.Decisions.Select(d => d.Id),
        ];
        foreach (var id in used)
        {
            var dash = id.LastIndexOf('-');
            if (dash > 0 && int.TryParse(id.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                _last[id[..dash]] = Math.Max(number, _last.GetValueOrDefault(id[..dash]));
        }
    }

    /// <summary>To be saved as <see cref="AppSpec.LastIds"/> together with the new ids.</summary>
    public IReadOnlyDictionary<string, int> LastIds => new Dictionary<string, int>(_last, StringComparer.Ordinal);

    /// <param name="prefix">F, FEA, REQ, DES, TST or QUE.</param>
    public string Next(string prefix)
    {
        var number = checked(_last.GetValueOrDefault(prefix) + 1);
        _last[prefix] = number;
        return string.Create(CultureInfo.InvariantCulture, $"{prefix}-{number}");
    }
}
