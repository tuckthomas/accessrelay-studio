using System.IO;
using System.Text.Json;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

internal sealed record ColabOwnership(Guid Account, Guid Id, decimal Reserved, decimal OpeningBalance,
    string? Endpoint = null);

// One journal across accounts, so a sign-in change cannot hide a pending runtime.
// The full ceiling stays charged across a crash. Only a confirmed clean stop
// with uninterrupted readings can release the unused portion of the hold.
internal sealed class ColabLedger : IDisposable
{
    private sealed record Snapshot(Dictionary<Guid, decimal> Spent, ColabOwnership? Pending);
    private readonly string _path;
    private readonly FileStream _lock;
    private Snapshot _data;
    internal ColabOwnership? Pending => _data.Pending;

    internal ColabLedger(string privateDirectory)
    {
        Directory.CreateDirectory(privateDirectory);
        _path = Path.Combine(privateDirectory, "colab-allowance.json");
        _lock = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            _data = File.Exists(_path)
                ? JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(_path)) ?? throw new InvalidDataException()
                : new([], null);
            if (_data.Spent == null || _data.Spent.Any(p => p.Key == Guid.Empty || p.Value < 0) ||
                Pending is { } p && (p.Id == Guid.Empty || p.Reserved <= 0 || p.OpeningBalance < p.Reserved ||
                    _data.Spent.GetValueOrDefault(p.Account) < p.Reserved))
                throw new InvalidDataException("Colab usage journal requires review.");
        }
        catch { _lock.Dispose(); throw; }
    }

    internal decimal Remaining(Guid account, decimal confirmed) =>
        Math.Max(0, confirmed - _data.Spent.GetValueOrDefault(account));

    internal void Reserve(ColabOwnership ownership)
    {
        if (Pending != null) throw new ColabException(ColabFailure.CleanupRequired);
        var spent = new Dictionary<Guid, decimal>(_data.Spent);
        spent[ownership.Account] = spent.GetValueOrDefault(ownership.Account) + ownership.Reserved;
        Save(new(spent, ownership));
    }

    internal void Bind(string endpoint) => Save(_data with { Pending = Pending! with { Endpoint = endpoint } });

    internal void Close(decimal? measured)
    {
        var p = Pending!;
        var spent = new Dictionary<Guid, decimal>(_data.Spent);
        spent[p.Account] += (measured ?? p.Reserved) - p.Reserved;
        Save(new(spent, null));
    }

    private void Save(Snapshot next)
    {
        string temp = _path + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, next);
                output.Flush(true);
            }
            File.Move(temp, _path, true);
            _data = next;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void Dispose() => _lock.Dispose();
}
