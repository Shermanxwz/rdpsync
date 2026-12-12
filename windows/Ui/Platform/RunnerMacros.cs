// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace RdpSync.Platform;

[AttributeUsage(AttributeTargets.Property)]
internal sealed class RunnerFieldAttribute : Attribute
{
    public string Name { get; set; } = "";
}

/// <summary>Substitute explicitly exposed, non-secret profile properties exactly once.</summary>
internal static class RunnerMacros
{
    private static readonly Regex Token = new("%([A-Za-z0-9_]+)%", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));
    private static IEnumerable<(string Token, PropertyInfo Field)> Properties(Type type)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var field = property.GetCustomAttribute<RunnerFieldAttribute>(true);
            if (field != null && property.CanRead && property.GetIndexParameters().Length == 0)
                yield return ("%" + field.Name + "%", property);
        }
    }

    public static Dictionary<string, string> GetOtherNames(Type type) =>
        Properties(type).ToDictionary(entry => entry.Field.Name, entry => entry.Token);
    public static bool UsesPassword(string? text) => text?.Contains("%1RM_PASSWORD%", StringComparison.OrdinalIgnoreCase) == true ||
        text?.Contains("%PASSWORD%", StringComparison.OrdinalIgnoreCase) == true;

    public static string Replace(object model, string template)
    {
        if (string.IsNullOrEmpty(template)) return string.Empty;
        if (UsesPassword(template)) throw new InvalidOperationException("A password cannot be placed in an external command.");
        var fields = Properties(model.GetType()).ToDictionary(x => x.Token, x => x.Field, StringComparer.OrdinalIgnoreCase);
        return Token.Replace(template, match => fields.TryGetValue(match.Value, out var property)
            ? Convert.ToString(property.GetValue(model), CultureInfo.InvariantCulture) ?? ""
            : match.Value);
    }
}
