using System.Globalization;
using System.Text.Json;
using DnsMonitor.Data;
using DnsMonitor.Shared;

namespace DnsMonitor.Receiver;

/// <summary>Pojedyncza przesłanka alertu — widoczna dla administratora jako uzasadnienie.</summary>
public sealed class AlertIndicator
{
    public string Rule { get; set; } = "";
    public string Description { get; set; } = "";
    public double Value { get; set; }
    public double Threshold { get; set; }
    public List<string> Examples { get; set; } = new();
}

public sealed class AlertCandidate
{
    public string ClientIp { get; set; } = "";
    public int Severity { get; set; }
    public string Title { get; set; } = "";
    public long WindowFromMs { get; set; }
    public long WindowToMs { get; set; }
    public List<AlertIndicator> Indicators { get; set; } = new();
}

public static class AlertSeverity
{
    public const int Observation = 1, Suspicious = 2, High = 3;

    public static string Text(int severity) => severity switch
    {
        High => "Wysokie",
        Suspicious => "Podejrzane",
        _ => "Obserwacja",
    };
}

/// <summary>
/// Wykrywanie nietypowej aktywności DNS na przesuwanym oknie czasu (czas zdarzenia).
///
/// Każda reguła daje co najwyżej jedną <see cref="AlertIndicator">przesłankę</see>. Pojedyncza przesłanka
/// skutkuje wyłącznie wpisem informacyjnym („Obserwacja”); poziom „Podejrzane” wymaga co najmniej dwóch
/// niezależnych przesłanek dla tego samego klienta w jednym oknie. Silnik niczego nie oznacza jako złośliwe —
/// wskazuje aktywność wartą sprawdzenia i podaje zmierzone wartości oraz progi.
/// </summary>
public sealed class AlertEngine
{
    private const int MaxNamesPerParent = 3000;
    private const int MaxParentsPerBucket = 500;

    private sealed class ParentStats
    {
        public readonly HashSet<string> Names = new(StringComparer.Ordinal);
        public long LabelLengthSum;
        public double EntropySum;
        public long Samples;
    }

    private sealed class Bucket
    {
        public long Total, Failures, LongNames, NewDomains, TxtQueries;
        public readonly List<string> LongExamples = new();
        public readonly List<string> NewExamples = new();
        public readonly List<string> FailExamples = new();
        public readonly Dictionary<string, ParentStats> Parents = new(StringComparer.Ordinal);
    }

    private readonly object _lock = new();
    private readonly Dictionary<(string Ip, long Minute), Bucket> _buckets = new();
    private readonly Func<AlertSettings> _settings;

    public AlertEngine(Func<AlertSettings> settings) => _settings = settings;

    public void Observe(IReadOnlyList<IngestedEvent> events, long nowMs)
    {
        var s = _settings();
        if (!s.Enabled || events.Count == 0) return;
        long oldest = nowMs - (s.WindowMinutes + 1) * 60_000L;
        lock (_lock)
        {
            foreach (var e in events)
            {
                if (e.TimestampMs < oldest) continue; // zdarzenia odtwarzane z bufora po dłuższej przerwie nie budzą alertów
                if (s.ExcludedClients.Contains(e.ClientIp)) continue;
                var key = (e.ClientIp, e.TimestampMs / 60_000);
                if (!_buckets.TryGetValue(key, out var b)) _buckets[key] = b = new Bucket();
                b.Total++;
                if (e.RCode > 0)
                {
                    b.Failures++;
                    AddExample(b.FailExamples, e.Domain);
                }
                if (e.Domain.Length >= s.LongNameLength)
                {
                    b.LongNames++;
                    AddExample(b.LongExamples, e.Domain);
                }
                if (e.NewDomain)
                {
                    b.NewDomains++;
                    AddExample(b.NewExamples, e.Domain);
                }
                if (e.QType is 16 or 10) b.TxtQueries++;

                if (e.Domain.EndsWith(".arpa", StringComparison.Ordinal)) continue;
                string parent = DnsNames.ParentDomain(e.Domain);
                if (parent.Length == e.Domain.Length) continue;
                if (IsTrusted(parent, s)) continue;
                if (!b.Parents.TryGetValue(parent, out var ps))
                {
                    if (b.Parents.Count >= MaxParentsPerBucket) continue;
                    b.Parents[parent] = ps = new ParentStats();
                }
                if (ps.Names.Count < MaxNamesPerParent && ps.Names.Add(e.Domain))
                {
                    string sub = e.Domain[..(e.Domain.Length - parent.Length - 1)];
                    int longest = 0;
                    foreach (var label in sub.Split('.')) longest = Math.Max(longest, label.Length);
                    ps.LabelLengthSum += longest;
                    ps.EntropySum += Entropy(sub);
                    ps.Samples++;
                }
            }
        }
    }

    private static bool IsTrusted(string parent, AlertSettings s)
    {
        foreach (var suffix in s.TrustedDomainSuffixes)
        {
            var t = suffix.Trim().TrimStart('.').ToLowerInvariant();
            if (t.Length == 0) continue;
            if (parent == t || parent.EndsWith("." + t, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static void AddExample(List<string> list, string value)
    {
        if (list.Count < 5 && !list.Contains(value)) list.Add(value.Length > 120 ? value[..120] + "…" : value);
    }

    public static double Entropy(string s)
    {
        if (s.Length == 0) return 0;
        Span<int> counts = stackalloc int[128];
        int n = 0;
        foreach (char c in s)
        {
            if (c < 128) { counts[c]++; n++; }
        }
        if (n == 0) return 0;
        double h = 0;
        foreach (int c in counts)
        {
            if (c == 0) continue;
            double p = (double)c / n;
            h -= p * Math.Log2(p);
        }
        return h;
    }

    /// <param name="baselinePerWindow">Średnia liczba zapytań klienta na okno analizy z poprzedniej doby (null = brak historii).</param>
    public List<AlertCandidate> Evaluate(long nowMs, Func<string, double?> baselinePerWindow)
    {
        var s = _settings();
        var result = new List<AlertCandidate>();
        if (!s.Enabled) return result;
        long toMinute = nowMs / 60_000;
        long fromMinute = toMinute - s.WindowMinutes + 1;
        var pl = CultureInfo.GetCultureInfo("pl-PL");

        Dictionary<string, List<Bucket>> perClient;
        lock (_lock)
        {
            foreach (var key in _buckets.Keys.Where(k => k.Minute < fromMinute - 1).ToList()) _buckets.Remove(key);
            perClient = _buckets.Where(kv => kv.Key.Minute >= fromMinute && kv.Key.Minute <= toMinute)
                .GroupBy(kv => kv.Key.Ip).ToDictionary(g => g.Key, g => g.Select(kv => kv.Value).ToList());

            foreach (var (ip, buckets) in perClient)
            {
                var indicators = new List<AlertIndicator>();
                long total = buckets.Sum(b => b.Total);
                long failures = buckets.Sum(b => b.Failures);
                long longNames = buckets.Sum(b => b.LongNames);
                long newDomains = buckets.Sum(b => b.NewDomains);
                long txt = buckets.Sum(b => b.TxtQueries);
                string window = $"{s.WindowMinutes} min";

                if (total >= s.HighVolumeQueries)
                    indicators.Add(new AlertIndicator
                    {
                        Rule = "high-volume",
                        Description = $"Bardzo duża liczba zapytań: {total.ToString("N0", pl)} w ciągu {window} (próg: {s.HighVolumeQueries.ToString("N0", pl)}).",
                        Value = total, Threshold = s.HighVolumeQueries,
                    });

                if (longNames >= s.LongNameCount)
                    indicators.Add(new AlertIndicator
                    {
                        Rule = "long-names",
                        Description = $"Nietypowo długie nazwy domen (≥ {s.LongNameLength} znaków): {longNames.ToString("N0", pl)} zapytań w ciągu {window} (próg: {s.LongNameCount}).",
                        Value = longNames, Threshold = s.LongNameCount,
                        Examples = buckets.SelectMany(b => b.LongExamples).Distinct().Take(5).ToList(),
                    });

                if (failures >= s.FailureCount && total > 0 && (double)failures / total >= s.FailureRatio)
                    indicators.Add(new AlertIndicator
                    {
                        Rule = "failures",
                        Description = $"Duża liczba nieudanych zapytań: {failures.ToString("N0", pl)} z {total.ToString("N0", pl)} ({(double)failures / total:P0}) w ciągu {window} (progi: {s.FailureCount} i {s.FailureRatio:P0}).",
                        Value = failures, Threshold = s.FailureCount,
                        Examples = buckets.SelectMany(b => b.FailExamples).Distinct().Take(5).ToList(),
                    });

                double? baseline = baselinePerWindow(ip);
                if (baseline is > 0 && total >= s.SpikeMinQueries && total >= baseline.Value * s.SpikeFactor)
                    indicators.Add(new AlertIndicator
                    {
                        Rule = "spike",
                        Description = $"Nagły wzrost liczby zapytań: {total.ToString("N0", pl)} w ciągu {window} przy średniej {baseline.Value.ToString("N0", pl)} z poprzedniej doby (wzrost {total / baseline.Value:N1}×, próg: {s.SpikeFactor:N1}×).",
                        Value = total / baseline.Value, Threshold = s.SpikeFactor,
                    });

                if (newDomains >= s.NewDomainCount)
                    indicators.Add(new AlertIndicator
                    {
                        Rule = "new-domains",
                        Description = $"Częste odpytywanie domen niewidzianych wcześniej w sieci: {newDomains.ToString("N0", pl)} nowych nazw w ciągu {window} (próg: {s.NewDomainCount}).",
                        Value = newDomains, Threshold = s.NewDomainCount,
                        Examples = buckets.SelectMany(b => b.NewExamples).Distinct().Take(5).ToList(),
                    });

                // Tunelowanie DNS: wiele unikalnych poddomen jednej domeny nadrzędnej + etykiety wyglądające na zakodowane dane.
                var parents = new Dictionary<string, (HashSet<string> Names, long Len, double Ent, long N)>(StringComparer.Ordinal);
                foreach (var b in buckets)
                {
                    foreach (var (parent, ps) in b.Parents)
                    {
                        if (!parents.TryGetValue(parent, out var agg)) agg = (new HashSet<string>(StringComparer.Ordinal), 0, 0, 0);
                        agg.Names.UnionWith(ps.Names);
                        parents[parent] = (agg.Names, agg.Len + ps.LabelLengthSum, agg.Ent + ps.EntropySum, agg.N + ps.Samples);
                    }
                }
                bool tunnelCount = false, tunnelEncoded = false;
                var worst = parents.Where(p => p.Value.Names.Count >= s.TunnelUniqueSubdomains)
                    .OrderByDescending(p => p.Value.Names.Count).FirstOrDefault();
                if (worst.Key != null)
                {
                    tunnelCount = true;
                    var (names, len, ent, n) = worst.Value;
                    indicators.Add(new AlertIndicator
                    {
                        Rule = "tunnel-unique-subdomains",
                        Description = $"Wiele unikalnych poddomen jednej domeny: {names.Count.ToString("N0", pl)} różnych nazw w domenie {worst.Key} w ciągu {window} (próg: {s.TunnelUniqueSubdomains}).",
                        Value = names.Count, Threshold = s.TunnelUniqueSubdomains,
                        Examples = names.Take(5).ToList(),
                    });
                    double avgLen = n > 0 ? (double)len / n : 0;
                    double avgEnt = n > 0 ? ent / n : 0;
                    if (avgLen >= s.TunnelAvgLabelLength || avgEnt >= s.TunnelEntropy)
                    {
                        tunnelEncoded = true;
                        indicators.Add(new AlertIndicator
                        {
                            Rule = "tunnel-encoded-labels",
                            Description = $"Poddomeny w {worst.Key} wyglądają na zakodowane dane: średnia długość etykiety {avgLen:N1} znaków (próg: {s.TunnelAvgLabelLength:N0}), entropia {avgEnt:N2} bit/znak (próg: {s.TunnelEntropy:N1}).",
                            Value = Math.Max(avgLen / s.TunnelAvgLabelLength, avgEnt / s.TunnelEntropy), Threshold = 1,
                        });
                    }
                }
                if (txt >= s.TunnelTxtQueries)
                    indicators.Add(new AlertIndicator
                    {
                        Rule = "tunnel-txt-volume",
                        Description = $"Duża liczba zapytań typu TXT/NULL: {txt.ToString("N0", pl)} w ciągu {window} (próg: {s.TunnelTxtQueries}).",
                        Value = txt, Threshold = s.TunnelTxtQueries,
                    });

                if (indicators.Count == 0) continue;
                int severity = indicators.Count >= s.IndicatorsForHigh ? AlertSeverity.High
                    : indicators.Count >= s.IndicatorsForSuspicious ? AlertSeverity.Suspicious
                    : AlertSeverity.Observation;
                string title = tunnelCount && tunnelEncoded
                    ? "Podejrzenie tunelowania DNS"
                    : indicators.Count == 1 ? TitleFor(indicators[0].Rule) : $"Nietypowa aktywność DNS (przesłanek: {indicators.Count})";
                result.Add(new AlertCandidate
                {
                    ClientIp = ip,
                    Severity = severity,
                    Title = title,
                    WindowFromMs = fromMinute * 60_000,
                    WindowToMs = (toMinute + 1) * 60_000,
                    Indicators = indicators,
                });
            }
        }
        return result;
    }

    private static string TitleFor(string rule) => rule switch
    {
        "high-volume" => "Bardzo duża liczba zapytań",
        "long-names" => "Nietypowo długie nazwy domen",
        "failures" => "Duża liczba nieudanych zapytań",
        "spike" => "Nagły wzrost liczby zapytań",
        "new-domains" => "Częste odpytywanie nowych domen",
        "tunnel-unique-subdomains" => "Wiele unikalnych poddomen jednej domeny",
        "tunnel-txt-volume" => "Duża liczba zapytań TXT",
        _ => "Nietypowa aktywność DNS",
    };

    public static AlertRow ToRow(AlertCandidate c, string? computer, long nowMs) => new()
    {
        Created = nowMs,
        Updated = nowMs,
        WindowFrom = c.WindowFromMs,
        WindowTo = c.WindowToMs,
        ClientIp = c.ClientIp,
        Computer = computer,
        Severity = c.Severity,
        Title = c.Title,
        Reasons = JsonSerializer.Serialize(c.Indicators),
    };
}
