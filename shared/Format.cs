using System;
using System.Globalization;

namespace CapsulPlugins;

/// <summary>Числа и время для виджетов и для голоса. Без WPF — проверяется тестами.</summary>
public static class Format
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Коротко для виджета: 950, 12.4k, 3.1M, 1.2B.</summary>
    public static string Tokens(long n) => n switch
    {
        >= 1_000_000_000 => (n / 1_000_000_000.0).ToString("0.0", Inv) + "B",
        >= 1_000_000 => (n / 1_000_000.0).ToString("0.0", Inv) + "M",
        >= 1_000 => (n / 1_000.0).ToString("0.0", Inv) + "k",
        _ => n.ToString(Inv),
    };

    /// <summary>Для голоса: «12,4 миллиона токенов», «850 тысяч токенов», «320 токенов».</summary>
    public static string SpokenTokens(long n)
    {
        if (n >= 1_000_000_000) return Scaled(n / 1_000_000_000.0, "миллиард", "миллиарда", "миллиардов") + " токенов";
        if (n >= 1_000_000) return Scaled(n / 1_000_000.0, "миллион", "миллиона", "миллионов") + " токенов";
        if (n >= 1_000) return Scaled(n / 1_000.0, "тысяча", "тысячи", "тысяч") + " токенов";
        return n.ToString(Ru) + " " + Plural(n, "токен", "токена", "токенов");
    }

    /// <summary>«1,2 миллиона», «5 миллионов», «21 тысяча»: с дробью — всегда родительный падеж единственного числа.</summary>
    private static string Scaled(double v, string one, string few, string many)
    {
        double r = v >= 100 ? Math.Round(v) : Math.Round(v, 1);
        bool whole = r == Math.Floor(r);
        string num = r.ToString(whole ? "0" : "0.#", Ru);
        return num + " " + (whole ? Plural((long)r, one, few, many) : few);
    }

    public static string Plural(long n, string one, string few, string many)
    {
        long a = Math.Abs(n) % 100;
        if (a is >= 11 and <= 14) return many;
        return (a % 10) switch
        {
            1 => one,
            2 or 3 or 4 => few,
            _ => many,
        };
    }

    /// <summary>Сколько до сброса: «через 2 ч 14 мин», «через 3 дн 5 ч», «меньше минуты»; пусто — время неизвестно.</summary>
    public static string Until(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at == null) return "";
        TimeSpan d = at.Value - now;
        if (d <= TimeSpan.Zero) return "уже сброшен";
        if (d.TotalMinutes < 1) return "через минуту";
        if (d.TotalHours < 1) return $"через {(int)Math.Ceiling(d.TotalMinutes)} мин";
        if (d.TotalDays < 1) return $"через {(int)d.TotalHours} ч {d.Minutes} мин";
        return $"через {(int)d.TotalDays} дн {d.Hours} ч";
    }

    /// <summary>Для голоса: «через 2 часа 14 минут», «через 3 дня».</summary>
    public static string SpokenUntil(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at == null) return "";
        TimeSpan d = at.Value - now;
        if (d <= TimeSpan.Zero) return "уже сброшен";
        if (d.TotalMinutes < 1) return "меньше чем через минуту";
        if (d.TotalHours < 1)
        {
            int m = (int)Math.Ceiling(d.TotalMinutes);
            return $"через {m} {Plural(m, "минуту", "минуты", "минут")}";
        }
        if (d.TotalDays < 1)
        {
            int h = (int)d.TotalHours;
            return $"через {h} {Plural(h, "час", "часа", "часов")}" + (d.Minutes > 0 ? $" {d.Minutes} {Plural(d.Minutes, "минуту", "минуты", "минут")}" : "");
        }
        int days = (int)d.TotalDays;
        return $"через {days} {Plural(days, "день", "дня", "дней")}" + (d.Hours > 0 ? $" {d.Hours} {Plural(d.Hours, "час", "часа", "часов")}" : "");
    }

    public static string Percent(double p) => Math.Round(p).ToString(Inv) + "%";

    /// <summary>Деньги: «$0.42», «¥3.10».</summary>
    public static string Money(decimal v, string currency) => (currency.ToUpperInvariant() switch
    {
        "USD" => "$",
        "CNY" => "¥",
        "EUR" => "€",
        _ => currency + " ",
    }) + v.ToString("0.00", Inv);

    /// <summary>Деньги для голоса: «0,42 доллара», «3,1 юаня», «275 рублей».</summary>
    public static string SpokenMoney(decimal v, string currency)
    {
        string n = v.ToString(v >= 100 ? "0" : "0.##", Ru);
        bool whole = v == Math.Floor(v);
        long iv = (long)Math.Floor(v);
        return currency.ToUpperInvariant() switch
        {
            "USD" => n + " " + (whole ? Plural(iv, "доллар", "доллара", "долларов") : "доллара"),
            "CNY" => n + " " + (whole ? Plural(iv, "юань", "юаня", "юаней") : "юаня"),
            "EUR" => n + " евро",
            "RUB" => n + " " + (whole ? Plural(iv, "рубль", "рубля", "рублей") : "рубля"),
            "UAH" => n + " " + (whole ? Plural(iv, "гривна", "гривны", "гривен") : "гривны"),
            "KZT" => n + " тенге",
            _ => n + " " + currency,
        };
    }
}
