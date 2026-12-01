using Microsoft.AspNetCore.Components;

namespace redb.Tsak.Web.Services;

/// <summary>
/// A page's meaningful state (time range, filters, sub-tab) kept in the address query, so that it survives a reload,
/// a shared link and a change of node through the switcher (which keeps the query). The address is replaced, not
/// pushed: changing a filter does not add a step to the browser history.
/// </summary>
public static class QueryState
{
    /// <summary>Writes <paramref name="value"/> under <paramref name="name"/>; an empty value or the default removes the parameter.</summary>
    public static void Set(NavigationManager nav, string name, string? value, string? defaultValue = null)
    {
        ArgumentNullException.ThrowIfNull(nav);
        var keep = string.IsNullOrEmpty(value) || value == defaultValue ? null : value;
        var target = nav.GetUriWithQueryParameter(name, keep);
        if (target != nav.Uri)
            nav.NavigateTo(target, replace: true);
    }

    /// <summary>Writes several parameters at once (one address change); empty values remove theirs.</summary>
    public static void Set(NavigationManager nav, IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(nav);
        var parameters = values.ToDictionary(kv => kv.Key, kv => (object?)(string.IsNullOrEmpty(kv.Value) ? null : kv.Value));
        var target = nav.GetUriWithQueryParameters(parameters);
        if (target != nav.Uri)
            nav.NavigateTo(target, replace: true);
    }

    /// <summary>One of <paramref name="allowed"/> (any case, returned as listed), else <paramref name="fallback"/>.</summary>
    public static string OneOf(string? value, IReadOnlyList<string> allowed, string fallback) =>
        allowed.FirstOrDefault(a => string.Equals(a, value, StringComparison.OrdinalIgnoreCase)) ?? fallback;

    /// <summary>One of <paramref name="allowed"/> parsed from <paramref name="value"/>, else <paramref name="fallback"/>.</summary>
    public static int OneOf(string? value, IReadOnlyList<int> allowed, int fallback) =>
        int.TryParse(value, out var n) && allowed.Contains(n) ? n : fallback;
}
