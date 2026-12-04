using System.Runtime.CompilerServices;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Parser.Parts;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace DwmPdf;

// PdfPig constructs page factories itself. Key the document-wide default
// viewing configuration to its scanner, including the lifetime of that scanner.
internal sealed class GlyphOptionalContent
{
    private static readonly ConditionalWeakTable<IPdfTokenScanner, GlyphOptionalContent> Documents = new();
    private readonly Dictionary<DictionaryToken, bool?> _groups = new(ReferenceEqualityComparer.Instance);

    internal static void Register(PdfDocument document)
    {
        var scanner = document.Structure.TokenScanner;
        try { ReadConfiguration(document.Structure.Catalog.CatalogDictionary, scanner); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            Documents.Remove(scanner);
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    private static void ReadConfiguration(DictionaryToken catalog, IPdfTokenScanner scanner)
    {
        if (!catalog.TryGet(NameToken.Create("OCProperties"), scanner, out DictionaryToken? properties)) return;
        var configuration = Documents.GetValue(scanner, static _ => new());
        if (!properties.TryGet(NameToken.Create("D"), scanner, out DictionaryToken? defaults) ||
            !properties.TryGet(NameToken.Create("OCGs"), scanner, out ArrayToken? groups)) return;

        // The initial state is ON unless the default configuration specifies OFF.
        string state = defaults.TryGet(NameToken.Create("BaseState"), scanner, out NameToken? initial)
            ? initial.Data : "ON";
        bool? defaultOn = state switch { "ON" => true, "OFF" => false, _ => null };
        var knownGroups = Dictionaries(groups, scanner).ToArray();
        foreach (var group in knownGroups) configuration._groups[group] = defaultOn;
        foreach (var (key, on) in new[] { ("ON", true), ("OFF", false) })
        {
            if (!defaults.TryGet(NameToken.Create(key), scanner, out ArrayToken? list)) continue;
            foreach (var group in Dictionaries(list, scanner)) configuration._groups[group] = on;
        }

        var applications = defaults.TryGet(NameToken.Create("AS"), scanner, out ArrayToken? apps)
            ? Dictionaries(apps, scanner) : [];
        foreach (var application in applications)
        {
            if (!application.TryGet(NameToken.Create("Event"), scanner, out NameToken? kind) || kind.Data != "View") continue;
            if (!application.TryGet(NameToken.Create("Category"), scanner, out ArrayToken? categories)) continue;
            var listed = application.TryGet(NameToken.Create("OCGs"), scanner, out ArrayToken? subset)
                ? Dictionaries(subset, scanner) : Dictionaries(groups, scanner);
            foreach (var group in listed)
            {
                if (!group.TryGet(NameToken.Create("Usage"), scanner, out DictionaryToken? usage)) continue;
                foreach (var category in categories.Data.OfType<NameToken>())
                {
                    if (!usage.TryGet(category, scanner, out DictionaryToken? entry)) continue;
                    configuration._groups[group] = category.Data == "View" &&
                        entry.TryGet(NameToken.Create("ViewState"), scanner, out NameToken? view)
                        ? view.Data == "ON" : null;
                }
            }
        }
        // OCGs with no intent in common with the configuration are not subject
        // to visibility control. The default intent for both dictionaries is View.
        var intents = Intents(defaults);
        foreach (var group in knownGroups)
        {
            var groupIntents = Intents(group);
            if (!intents.Contains("All") && !groupIntents.Contains("All") && !intents.Overlaps(groupIntents))
                configuration._groups[group] = true;
        }

        HashSet<string> Intents(DictionaryToken owner)
        {
            if (!owner.TryGet(NameToken.Create("Intent"), out var token)) return ["View"];
            if (DirectObjectFinder.TryGet<NameToken>(token, scanner, out var name)) return [name.Data];
            if (DirectObjectFinder.TryGet<ArrayToken>(token, scanner, out var array))
                return array.Data.OfType<NameToken>().Select(n => n.Data).ToHashSet();
            return [];
        }
    }

    private static IEnumerable<DictionaryToken> Dictionaries(ArrayToken array, IPdfTokenScanner scanner)
    {
        foreach (var token in array.Data)
            if (DirectObjectFinder.TryGet<DictionaryToken>(token, scanner, out var dictionary)) yield return dictionary;
    }

    internal static bool? Evaluate(IToken membership, IPdfTokenScanner scanner)
    {
        if (!Documents.TryGetValue(scanner, out var configuration) ||
            !DirectObjectFinder.TryGet<DictionaryToken>(membership, scanner, out var entry)) return null;
        if (configuration._groups.TryGetValue(entry, out var groupState)) return groupState;
        if (!entry.TryGet(NameToken.Type, scanner, out NameToken? type) || type.Data != "OCMD") return null;
        if (entry.TryGet(NameToken.Create("VE"), scanner, out ArrayToken? expression)) return Expression(expression, 0);
        string policy = entry.TryGet(NameToken.Create("P"), scanner, out NameToken? name) ? name.Data : "AnyOn";
        if (!entry.TryGet(NameToken.Create("OCGs"), out var groups)) return true;
        if (DirectObjectFinder.TryGet<ArrayToken>(groups, scanner, out var array))
            return Combine(array.Data.Select(Group), policy);
        return Combine([Group(groups)], policy);

        bool? Group(IToken item) =>
            DirectObjectFinder.TryGet<DictionaryToken>(item, scanner, out var dict) &&
                configuration._groups.TryGetValue(dict, out var on) ? on : null;

        bool? Expression(ArrayToken expr, int depth)
        {
            if (depth > 32 || expr.Length < 2 || expr[0] is not NameToken op) return null;
            IEnumerable<bool?> values = expr.Data.Skip(1).Select(t =>
                DirectObjectFinder.TryGet<ArrayToken>(t, scanner, out var child) ? Expression(child, depth + 1) : Group(t));
            return op.Data switch
            {
                "And" => Combine(values, "AllOn"),
                "Or" => Combine(values, "AnyOn"),
                "Not" when expr.Length == 2 => !values.First(),
                _ => null,
            };
        }
    }

    private static bool? Combine(IEnumerable<bool?> values, string policy)
    {
        bool all = policy is "AllOn" or "AllOff";
        bool target = policy is "AnyOn" or "AllOn";
        if (!all && policy is not ("AnyOn" or "AnyOff")) return null;
        bool unknown = false;
        foreach (var value in values)
        {
            if (!value.HasValue) unknown = true;
            else if ((value == target) != all) return !all;
        }
        return unknown ? null : all;
    }
}

internal sealed partial class GlyphProcessor
{
    private readonly Stack<bool> _markedVisibility = [];
    private bool? OptionalVisibility(IToken membership) => GlyphOptionalContent.Evaluate(membership, PdfScanner);

    public override void BeginMarkedContent(NameToken tag, NameToken? props, DictionaryToken? dict)
    {
        bool visible = !_markedVisibility.TryPeek(out var parentVisible) || parentVisible;
        if (visible && tag.Data == "OC")
        {
            var membership = dict ?? (props is null ? null : ResourceStore.GetMarkedContentPropertiesDictionary(props));
            visible = membership is not null && OptionalVisibility(membership) is { } state
                ? state : throw new NotSupportedException("Unknown optional content visibility");
        }
        _markedVisibility.Push(visible);
    }

    public override void EndMarkedContent() => _markedVisibility.TryPop(out _);
}
