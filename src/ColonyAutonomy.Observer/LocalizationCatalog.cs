using System;
using System.Collections.Generic;
using System.IO;
using System.Xml.Linq;

namespace ColonyAutonomy.Observer;

/// <summary>
/// Clean-room loader for RimWorld <c>Languages/{English,Russian}/Keyed/ColonyAutonomy_Keys.xml</c> catalogs
/// used by the mobile Decision Inspector and automated EN/RU localization parity tests.
/// </summary>
public sealed class LocalizationCatalog
{
    private readonly Dictionary<string, string> _entries;

    public string LanguageCode { get; }
    public int Count => _entries.Count;
    public IReadOnlyDictionary<string, string> Entries => _entries;

    public LocalizationCatalog(string languageCode, Dictionary<string, string> entries)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            throw new ArgumentException("Language code cannot be empty.", nameof(languageCode));
        }

        ArgumentNullException.ThrowIfNull(entries);
        LanguageCode = languageCode;
        _entries = new Dictionary<string, string>(entries, StringComparer.Ordinal);
    }

    public string Resolve(string key) =>
        !string.IsNullOrEmpty(key) && _entries.TryGetValue(key, out string? value) ? value : key;

    public static LocalizationCatalog LoadFromRimWorldKeyedXml(string languageCode, string xmlFilePath)
    {
        if (string.IsNullOrWhiteSpace(xmlFilePath) || !File.Exists(xmlFilePath))
        {
            throw new FileNotFoundException($"Localization XML file not found: '{xmlFilePath}'.", xmlFilePath);
        }

        string xmlText = File.ReadAllText(xmlFilePath);
        return ParseRimWorldKeyedXml(languageCode, xmlText);
    }

    public static LocalizationCatalog ParseRimWorldKeyedXml(string languageCode, string xmlContent)
    {
        XDocument doc = XDocument.Parse(xmlContent, LoadOptions.None);
        XElement? root = doc.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "LanguageData", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("RimWorld Keyed XML root element must be <LanguageData>.");
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (XElement child in root.Elements())
        {
            string key = child.Name.LocalName;
            if (map.ContainsKey(key))
            {
                throw new InvalidOperationException($"Duplicate localization key '{key}' in language '{languageCode}'.");
            }

            string val = child.Value.Trim();
            if (string.IsNullOrEmpty(val))
            {
                throw new InvalidOperationException($"Empty localization value for key '{key}' in language '{languageCode}'.");
            }

            map[key] = val;
        }

        return new LocalizationCatalog(languageCode, map);
    }
}
