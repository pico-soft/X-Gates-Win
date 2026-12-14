using XGates.Core.Xray.Link;

namespace XGates.Core.Xray;

/// <summary>Фильтры по заявленной в имени стране и по сохранённому результату фактического выходного IP.</summary>
public static class LocationFilter
{
    private sealed record Country(string name, string code, IReadOnlyList<string> aliases, string flag);

    private static Country C(string name, string code, params string[] aliases) =>
        new(name, code, aliases.Select(normalize).ToArray(), flag(code));

    private static readonly IReadOnlyList<Country> COUNTRIES =
    [
        C("Австралия", "AU", "australia", "австралия"),
        C("Австрия", "AT", "austria", "австрия"),
        C("Азербайджан", "AZ", "azerbaijan", "азербайджан"),
        C("Албания", "AL", "albania", "албания"),
        C("Аргентина", "AR", "argentina", "аргентина"),
        C("Армения", "AM", "armenia", "армения"),
        C("Бельгия", "BE", "belgium", "бельгия"),
        C("Болгария", "BG", "bulgaria", "болгария"),
        C("Бразилия", "BR", "brazil", "brasil", "бразилия"),
        C("Великобритания", "GB", "uk", "united kingdom", "great britain", "britain", "england", "великобритания", "англия"),
        C("Венгрия", "HU", "hungary", "венгрия"),
        C("Вьетнам", "VN", "vietnam", "вьетнам"),
        C("Германия", "DE", "germany", "deutschland", "германия"),
        C("Гонконг", "HK", "hong kong", "hongkong", "гонконг"),
        C("Греция", "GR", "greece", "греция"),
        C("Грузия", "GE", "georgia", "грузия"),
        C("Дания", "DK", "denmark", "дания"),
        C("Египет", "EG", "egypt", "египет"),
        C("Израиль", "IL", "israel", "израиль"),
        C("Индия", "IN", "india", "индия"),
        C("Ирландия", "IE", "ireland", "ирландия"),
        C("Исландия", "IS", "iceland", "исландия"),
        C("Испания", "ES", "spain", "españa", "espana", "испания"),
        C("Италия", "IT", "italy", "italia", "италия"),
        C("Казахстан", "KZ", "kazakhstan", "казахстан"),
        C("Канада", "CA", "canada", "канада"),
        C("Кипр", "CY", "cyprus", "кипр"),
        C("Латвия", "LV", "latvia", "латвия"),
        C("Литва", "LT", "lithuania", "литва"),
        C("Люксембург", "LU", "luxembourg", "люксембург"),
        C("Малайзия", "MY", "malaysia", "малайзия"),
        C("Мексика", "MX", "mexico", "méxico", "mexico", "мексика"),
        C("Молдова", "MD", "moldova", "молдова"),
        C("Нидерланды", "NL", "netherlands", "holland", "нидерланды", "голландия"),
        C("Новая Зеландия", "NZ", "new zealand", "новая зеландия"),
        C("Норвегия", "NO", "norway", "норвегия"),
        C("ОАЭ", "AE", "uae", "united arab emirates", "emirates", "dubai", "оаэ", "дубай"),
        C("Польша", "PL", "poland", "polska", "польша"),
        C("Португалия", "PT", "portugal", "португалия"),
        C("Россия", "RU", "russia", "россия"),
        C("Румыния", "RO", "romania", "румыния"),
        C("Сербия", "RS", "serbia", "сербия"),
        C("Сингапур", "SG", "singapore", "сингапур"),
        C("Словакия", "SK", "slovakia", "словакия"),
        C("Словения", "SI", "slovenia", "словения"),
        C("США", "US", "usa", "united states", "united states of america", "america", "сша", "соединенные штаты"),
        C("Тайвань", "TW", "taiwan", "тайвань"),
        C("Таиланд", "TH", "thailand", "таиланд"),
        C("Турция", "TR", "turkey", "turkiye", "türkiye", "турция"),
        C("Украина", "UA", "ukraine", "украина"),
        C("Финляндия", "FI", "finland", "финляндия"),
        C("Франция", "FR", "france", "франция"),
        C("Хорватия", "HR", "croatia", "хорватия"),
        C("Чехия", "CZ", "czech", "czechia", "czech republic", "чехия"),
        C("Чили", "CL", "chile", "чили"),
        C("Швейцария", "CH", "switzerland", "swiss", "швейцария"),
        C("Швеция", "SE", "sweden", "швеция"),
        C("Эстония", "EE", "estonia", "эстония"),
        C("Южная Корея", "KR", "south korea", "korea", "южная корея", "корея"),
        C("ЮАР", "ZA", "south africa", "юар", "южная африка"),
        C("Япония", "JP", "japan", "япония"),
    ];

    private static string normalize(string value) => value.Trim().ToLowerInvariant().Replace('ё', 'е');

    private static string flag(string code) => string.Concat(code.ToUpperInvariant().Select(c => char.ConvertFromUtf32(0x1F1E6 + c - 'A')));

    private static bool containsCode(string normalizedName, string code)
    {
        var c = code.ToLowerInvariant();
        var at = normalizedName.IndexOf(c, StringComparison.Ordinal);
        while (at >= 0)
        {
            var left = at == 0 || !char.IsLetterOrDigit(normalizedName[at - 1]);
            var end = at + c.Length;
            var right = end == normalizedName.Length || !char.IsLetterOrDigit(normalizedName[end]);
            if (left && right) return true;
            at = normalizedName.IndexOf(c, at + 1, StringComparison.Ordinal);
        }
        return false;
    }

    private static bool matchesCountry(string normalizedName, Country country) =>
        normalizedName.Contains(country.flag, StringComparison.Ordinal) ||
        country.aliases.Any(alias => alias.Length <= 3 ? containsCode(normalizedName, alias) : normalizedName.Contains(alias, StringComparison.Ordinal)) ||
        containsCode(normalizedName, country.code);

    private static Country? countryForQuery(string query)
    {
        var q = normalize(query);
        return COUNTRIES.FirstOrDefault(c => normalize(c.name) == q || c.code.Equals(q, StringComparison.OrdinalIgnoreCase) ||
            c.flag == query.Trim() || c.aliases.Contains(q));
    }

    public static string? countryCode(string? query) => query == null ? null : countryForQuery(query)?.code;

    public static string? countryName(string? code) =>
        code == null ? null : COUNTRIES.FirstOrDefault(it => it.code.Equals(code, StringComparison.OrdinalIgnoreCase))?.name;

    public static bool matches(ServerProfile profile, string? query)
    {
        var q = normalize(query ?? "");
        if (q.Length == 0) return true;
        var name = normalize(profile.remarks);
        var country = countryForQuery(q);
        return country != null ? matchesCountry(name, country) : name.Contains(q, StringComparison.Ordinal);
    }

    public static bool matchesExitCountry(ServerProfile profile, string? query)
    {
        var q = normalize(query ?? "");
        if (q.Length == 0) return true;
        var country = countryForQuery(q);
        if (country == null) return normalize(profile.remarks).Contains(q, StringComparison.Ordinal);
        return country.code.Equals(ExitLocationStore.countryCode(profile), StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<string> declaredLocations(IEnumerable<ServerProfile> servers)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in servers)
        {
            var name = normalize(p.remarks);
            foreach (var country in COUNTRIES)
                if (matchesCountry(name, country)) found.Add(country.name);
        }
        return found.OrderBy(it => it, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<string> availableLocations(IEnumerable<ServerProfile> servers)
    {
        var found = declaredLocations(servers).ToHashSet(StringComparer.Ordinal);
        foreach (var p in servers)
            if (countryName(ExitLocationStore.countryCode(p)) is { } name) found.Add(name);
        return found.OrderBy(it => it, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static int discoveryPriority(ServerProfile profile, string? query)
    {
        var country = query == null ? null : countryForQuery(query);
        if (country == null) return 1;
        var name = normalize(profile.remarks);
        if (matchesCountry(name, country)) return 0;
        return COUNTRIES.Any(it => matchesCountry(name, it)) ? 2 : 1;
    }
}
