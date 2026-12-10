using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CapsulDock.Plugins;
using CapsulPlugins;

namespace SteamWishlistPlugin;

/// <summary>Последние цены списка желаемого (plugins-data\steam-wishlist\wishlist.json): виджет показывает их сразу после запуска.</summary>
public sealed class WishlistSnapshot
{
    public DateTimeOffset At { get; set; }
    public string Country { get; set; } = "";
    public List<GamePrice> Games { get; set; } = new();
}

/// <summary>
/// Цены Steam: игры из списка желаемого — какие со скидкой, почём и до какого числа. Голосом и в чате
/// («скидки в стиме», «сколько стоит &lt;игра&gt;»), виджетом «Список желаемого Steam», инструментом мозга steam_wishlist
/// и карточкой, когда игра подешевела.
/// </summary>
public sealed class SteamWishlistPlugin : ICapsulPlugin
{
    private IPluginHost? _host;
    private WishlistSettings _settings = new();
    private PriceBook _book = new();
    private WishlistSnapshot _snapshot = new();
    private DispatcherTimer? _timer;
    private int _refreshing;

    public string Id => "steam-wishlist";
    public string Name => "Цены Steam";
    public string Description => "Скидки и цены игр из вашего списка желаемого Steam: виджет, голос и карточка, когда игра подешевела.";

    internal WishlistSettings Settings => _settings;
    internal WishlistSnapshot Snapshot => _snapshot;
    internal PriceBook Book => _book;
    internal string? Error { get; private set; }
    internal bool Busy => _refreshing == 1;

    /// <summary>Цены обновились — виджеты перерисовываются.</summary>
    internal event Action? Updated;

    private string BookFile => Path.Combine(_host!.DataFolder, "prices.json");
    private string SnapshotFile => Path.Combine(_host!.DataFolder, "wishlist.json");

    public void Start(IPluginHost host)
    {
        _host = host;
        _settings = WishlistSettings.Load(host.DataFolder);
        _book = Load<PriceBook>(BookFile) ?? new PriceBook();
        _snapshot = Load<WishlistSnapshot>(SnapshotFile) ?? new WishlistSnapshot();

        host.AddCommand(new[] { "скидки в стиме", "скидки steam", "скидки в steam", "что со списком желаемого", "скидки в списке желаемого",
                "что подешевело в стиме", "есть скидки в стиме", "что по скидкам в стиме" },
            async _ =>
            {
                if (!_settings.HasProfile) return NoProfile;
                await RefreshAsync(force: DateTimeOffset.Now - _snapshot.At > TimeSpan.FromMinutes(30));
                return Error != null && _snapshot.Games.Count == 0 ? "Steam: " + Error + "." : WishlistText.SpokenSales(_snapshot.Games, _snapshot.Country);
            }, "Скидки в списке желаемого Steam");
        host.AddCommand(new[] { "сколько стоит *", "цена в стиме *", "почём в стиме *", "сколько стоит в стиме *" },
            ctx =>
            {
                if (!_settings.HasProfile || _snapshot.Games.Count == 0) return Task.FromResult<string?>(null);
                string q = ctx.Text.Replace("в стиме", "").Replace("в steam", "").Trim();
                GamePrice? g = WishlistText.Find(_snapshot.Games, q);
                if (g == null) return Task.FromResult<string?>(null); // не из списка — пусть отвечает кто-то другой
                _book.Games.TryGetValue(g.AppId, out PriceRecord? r);
                return Task.FromResult<string?>(WishlistText.SpokenGame(g, _snapshot.Country, r));
            }, "Цена игры из списка желаемого Steam");
        host.AddCommand(new[] { "обнови список желаемого", "обнови цены стим", "проверь скидки в стиме" },
            async _ =>
            {
                if (!_settings.HasProfile) return NoProfile;
                await RefreshAsync(force: true);
                return Error != null ? "Steam: " + Error + "." : WishlistText.SpokenSales(_snapshot.Games, _snapshot.Country);
            }, "Проверить цены Steam сейчас");
        host.AddCommand(new[] { "настрой стим", "настрой список желаемого", "настрой цены стим" }, _ =>
        {
            Application.Current.Dispatcher.BeginInvoke(new Action(OpenSettings));
            return Task.FromResult<string?>("Открываю настройки списка желаемого, сэр.");
        });

        host.AddBrainTool("steam_wishlist",
            "Список желаемого пользователя в Steam: цены игр в его регионе, скидки (процент, старая цена, до какого числа) и самая " +
            "низкая цена, что видел плагин. Вызывай, когда спрашивают про скидки в Steam, цену игры из списка желаемого или что купить подешевле.",
            new Dictionary<string, string> { ["game"] = "название игры, или all — весь список" },
            async args =>
            {
                if (!_settings.HasProfile) return "Профиль Steam не указан: пусть пользователь скажет «настрой стим».";
                await RefreshAsync(force: DateTimeOffset.Now - _snapshot.At > TimeSpan.FromMinutes(30));
                string q = (args.TryGetValue("game", out string? v) ? v : "").Trim();
                if (q.Length > 0 && !q.Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    GamePrice? g = WishlistText.Find(_snapshot.Games, q);
                    if (g != null)
                    {
                        _book.Games.TryGetValue(g.AppId, out PriceRecord? r);
                        return WishlistText.SpokenGame(g, _snapshot.Country, r) + $" Магазин: https://store.steampowered.com/app/{g.AppId}";
                    }
                }
                string report = WishlistText.Report(_snapshot.Games, _book, _snapshot.At);
                return (Error != null ? $"Последняя проверка не удалась ({Error}), цены ниже — с прошлой.\n" : "") + report;
            });

        host.AddWidget("wishlist", "Список желаемого Steam", () => new WishlistWidget(this));

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        _ = RefreshAsync();
        host.Log("запущен" + (_settings.HasProfile ? $", профиль {_settings.SteamId}, регион {_settings.Country}" : ", профиль не указан"));
    }

    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
    }

    private const string NoProfile = "Профиль Steam не указан. Скажите «настрой стим» и вставьте ссылку на профиль.";

    internal void OpenSettings()
    {
        var w = new WishlistSettingsWindow(this, _host!.DataFolder);
        if (w.ShowDialog() == true) _ = RefreshAsync(force: true);
    }

    internal void SetAlerts(bool on)
    {
        _settings.Alerts = on;
        try { _settings.Save(_host!.DataFolder); } catch { }
    }

    /// <summary>Раз в EveryHours часов (или сразу при force): список желаемого → цены → карточки.</summary>
    internal async Task RefreshAsync(bool force = false)
    {
        if (!_settings.HasProfile || _host == null) return;
        if (!force && DateTimeOffset.Now - _snapshot.At < TimeSpan.FromHours(Math.Max(1, _settings.EveryHours))
                   && string.Equals(_snapshot.Country, _settings.Country, StringComparison.OrdinalIgnoreCase)) return;
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        Updated?.Invoke();
        try
        {
            string country = _settings.Country;
            List<WishlistEntry> wishlist = await SteamClient.WishlistAsync(_settings.SteamId);
            List<GamePrice> prices = wishlist.Count == 0 ? new() : await SteamClient.PricesAsync(wishlist.Select(w => w.AppId).ToList(), country);
            // в порядке списка желаемого
            var order = wishlist.Select((w, i) => (w.AppId, rank: w.Priority > 0 ? w.Priority : 100000 + i)).ToDictionary(x => x.AppId, x => x.rank);
            prices = prices.OrderBy(p => order.TryGetValue(p.AppId, out int r) ? r : int.MaxValue).ToList();

            List<PriceAlert> alerts = _book.Update(prices, country, _settings.Mode, _settings.MinDiscount, DateTimeOffset.Now);
            _snapshot = new WishlistSnapshot { At = DateTimeOffset.Now, Country = country, Games = prices };
            Save(BookFile, _book);
            Save(SnapshotFile, _snapshot);
            Error = wishlist.Count == 0 ? "список желаемого пуст или закрыт настройками приватности" : null;
            if (alerts.Count > 0 && _settings.Alerts)
            {
                (string title, string text) = WishlistText.AlertCard(alerts);
                _host.Notify(title, text);
            }
            _host.Log($"цены обновлены: игр {prices.Count}, со скидкой {prices.Count(p => p.OnSale)}, карточек {alerts.Count}");
        }
        catch (Exception ex)
        {
            Error = ex is SteamException ? ex.Message : ex is HttpRequestException or TaskCanceledException ? "Steam не отвечает" : ex.Message;
            _host.Log("ошибка: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
        Updated?.Invoke();
    }

    /// <summary>Профиль или регион сменили — проверить заново, старые цены не годятся.</summary>
    internal void ProfileChanged()
    {
        _snapshot = new WishlistSnapshot();
        _book = new PriceBook();
        try
        {
            File.Delete(BookFile);
            File.Delete(SnapshotFile);
        }
        catch
        {
            // не страшно
        }
        Error = null;
    }

    private static T? Load<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    private void Save<T>(string path, T value)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(value));
        }
        catch (Exception ex)
        {
            _host?.Log("не сохранилось: " + ex.Message);
        }
    }
}
