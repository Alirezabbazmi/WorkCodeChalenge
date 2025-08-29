// See https://aka.ms/new-console-template for more information
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

Console.WriteLine("Hello, World!");
var rates = new[]
{
    new ConfigRate("USD", "CAD", 1.34),
    new ConfigRate("CAD", "GBP", 0.58),
    new ConfigRate("USD", "EUR", 0.86),
};

var test = CurrencyConverter.Instance;
test.UpdateConfiguration(rates.ToList());
var res = test.Convert("CAD", "EUR", 100);
if (res.IsExchangingSuccessful)
{
    Console.WriteLine($"Path: {res.Path}");
    Console.WriteLine($"From: {res.From}, To: {res.To}");
    Console.WriteLine($"Amount: {res.Amount}, Rate: {res.Cost}, Result: {res.ExchangeResult}");
}
else
{
    Console.WriteLine("No path found!");
}
public static class extensions
{
}
public sealed class ConfigRate
{
    public string From { get; set; }
    public string To { get; set; }
    public double Rate { get; set; }

    public ConfigRate(string From, string To, double Rate)
    {
        if (string.IsNullOrEmpty(From) || string.IsNullOrEmpty(To))
        {
            throw new ArgumentException("ivalid Code Name");
        }
        if (Rate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(Rate), "Rate Is not posetive");
        }
        this.From = ToUpperCode(From);
        this.To = ToUpperCode(To);
        this.Rate = Rate;
    }
    public static string ToUpperCode(string Code) => Code.Trim().ToUpperInvariant();

}


interface ICurrencyConverter
{
    void ClearConfiguration();
    void UpdateConfiguration(List<ConfigRate> configRates);
    ExchangeModel Convert(string FromCurrency, string ToCurrency, double amount);


}
public sealed class CurrencyConverterConfig
{
    public int MaxHops { get; init; } = 16;
    public int? OutputDecimalPlaces { get; init; } = null;
    public static CurrencyConverterConfig Insrance = new CurrencyConverterConfig();
}

public class CurrencyConverter : ICurrencyConverter
{
    public CurrencyConverter(CurrencyConverterConfig currencyConverter)
    {
        Config = currencyConverter ?? CurrencyConverterConfig.Insrance;
        Snapshot = PathSnapshot.Empty;
    }
    private ConcurrentDictionary<(string From, string To, long Version), PathCacheEntry> _pathCache =
    new ConcurrentDictionary<(string, string, long), PathCacheEntry>();
    public static CurrencyConverter Instance = new CurrencyConverter(CurrencyConverterConfig.Insrance);
    private volatile CurrencyConverterConfig Config;
    private volatile PathSnapshot Snapshot;

    public void ClearConfiguration()
    {
        Config = CurrencyConverterConfig.Insrance;
        Snapshot = PathSnapshot.Empty;
        _pathCache.Clear();
    }
    private double RoundAmount(double amount)
    {
        if (Config.OutputDecimalPlaces is int qs)
        {
            return Math.Round(amount, qs, MidpointRounding.ToEven);
        }
        return amount;
    }
    public ExchangeModel Convert(string FromCurrency, string ToCurrency, double amount)
    {
        if (amount == 0) return ExchangeModel.Fail(FromCurrency , ToCurrency , amount);
        if (string.IsNullOrWhiteSpace(FromCurrency) || string.IsNullOrWhiteSpace(ToCurrency))
            throw new ArgumentException("Currency codes must be non-empty.");

        var from = ConfigRate.ToUpperCode(FromCurrency);
        var to = ConfigRate.ToUpperCode(ToCurrency);

        if (from == to) return ExchangeModel.Success(from, from, to, 0, amount, RoundAmount(amount)); ;
        string Path = "";
        var snap = Snapshot;
        var key = (From: from, To: to, Version: snap.SnapshotVersion);
        if (!_pathCache.TryGetValue(key, out var entry))
        {
            entry =  FindShortestPathAndFactor(snap, from, to, Config.MaxHops , out  Path );
            _pathCache.TryAdd(key, entry);
        }

        if (!entry.Exists)
        {

            throw new InvalidOperationException($"No conversion path found from {from} to {to}.");

        }

        var result = amount * entry.Factor;
        return  ExchangeModel.Success(Path , from , to , entry.Factor , amount , RoundAmount(result));

    }

    public void UpdateConfiguration(List<ConfigRate> configRates)
    {
        if (configRates == null) throw new ArgumentNullException(nameof(configRates));

        var Presence = new Dictionary<string, List<NodePath>>(StringComparer.OrdinalIgnoreCase);

        void addEdge(string from, string to, double rate)
        {
            if (!Presence.TryGetValue(from, out var list))
            {
                list = new List<NodePath>();
                Presence[from] = list;
            }
            list.Add(new NodePath(to, rate));
        }
        configRates.ForEach(configRates =>
        {
            addEdge(configRates.From, configRates.To, configRates.Rate);
            addEdge(configRates.To, configRates.From, 1 / configRates.Rate);

        });

        var frozen = new Dictionary<string, IReadOnlyList<NodePath>>(Presence.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in Presence)
            frozen[kv.Key] = kv.Value.AsReadOnly();

        var newSnapshot = new PathSnapshot(
            Presence: frozen,
            version: Snapshot.SnapshotVersion + 1,
            createdUtc: DateTime.UtcNow
        );

        Interlocked.Exchange(ref Snapshot, newSnapshot);
        Interlocked.Exchange(ref _pathCache,
            new ConcurrentDictionary<(string, string, long), PathCacheEntry>());
    }
    private PathCacheEntry FindShortestPathAndFactor(PathSnapshot snap, string from, string to, int maxTrys , out string Path)
    {
        Path = "";
        if (!snap.Presence.TryGetValue(from, out var _))
            return PathCacheEntry.NoPath;

        var queue = new Queue<string>();
        var prev = new Dictionary<string, (string Parent, double RateFromParent)>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>();

        queue.Enqueue(from);
        visited.Add(from);
        var PathMaker = new List<string>();
        int Trys = 0;
        while (queue.Count > 0 && Trys <= maxTrys)
        {
            int levelSize = queue.Count;
            for (int i = 0; i < levelSize; i++)
            {
                var u = queue.Dequeue();
                if (!snap.Presence.TryGetValue(u, out var edges)) continue;

                foreach (var e in edges)
                {
                    if (visited.Contains(e.To)) continue;

                    visited.Add(e.To);
                    prev[e.To] = (Parent: u, RateFromParent: e.Rate);

                    if (string.Equals(e.To, to, StringComparison.OrdinalIgnoreCase))
                    {
                        double factor = 1.0;
                        string cur = to;
                        while (!string.Equals(cur, from, StringComparison.OrdinalIgnoreCase))
                        {
                            PathMaker.Add(cur);
                            var p = prev[cur];
                            factor *= p.RateFromParent;
                            cur = p.Parent;
                        }
                        PathMaker.Add(from);

                        PathMaker.Reverse();
                        Path = string.Join( " -> " , PathMaker );
                        return new PathCacheEntry(true, factor);
                    }

                    queue.Enqueue(e.To);
                }
            }
            Trys++;
        }
        return  PathCacheEntry.NoPath;
        
    }

}
public readonly struct ExchangeModel
{
    public bool IsExchangingSuccessful { get; }
    public  string Path  { get; }
    public string  From { get; }
    public string To { get; }
    public double Cost { get; }
    public double Amount { get; }
    public double ExchangeResult { get; }
    private ExchangeModel(bool success, string path, string from, string to, double cost, double amount, double exchangeResult)
    {
        IsExchangingSuccessful = success;
        Path = path ?? string.Empty;
        From = from;
        To = to;
        Cost = cost;
        Amount = amount;
        ExchangeResult = exchangeResult;
    }
    public static ExchangeModel Success(string path, string from, string to, double cost, double amount, double exchangeResult)
        => new ExchangeModel(true, path, from, to, cost, amount, exchangeResult);

    public static ExchangeModel Fail(string from, string to, double amount)
        => new ExchangeModel(false, "", from, to, 0.0, amount, 0.0);
}
public readonly struct NodePath
{
    public string To { get; }
    public double Rate { get; }
    public NodePath(string to, double rate) { To = to; Rate = rate; }
}
public sealed class PathSnapshot
{
    public IReadOnlyDictionary<string, IReadOnlyList<NodePath>> Presence { get; }
    public long SnapshotVersion { get; }
    public DateTime CreatedUtc { get; }

    public static PathSnapshot Empty { get; } =
        new PathSnapshot(new Dictionary<string, IReadOnlyList<NodePath>>(StringComparer.OrdinalIgnoreCase), 0, DateTime.UtcNow);

    public PathSnapshot(IReadOnlyDictionary<string, IReadOnlyList<NodePath>> Presence, long version, DateTime createdUtc)
    {
        this.Presence = Presence;
        SnapshotVersion = version;
        CreatedUtc = createdUtc;
    }
}

public readonly struct PathCacheEntry
{
    public bool Exists { get; }
    public double Factor { get; }
    public PathCacheEntry(bool exists, double factor) { Exists = exists; Factor = factor; }

    public static PathCacheEntry NoPath => new PathCacheEntry(false, 0.0);
}