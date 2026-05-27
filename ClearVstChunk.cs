using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace ObsClearVstDemo;

/// <summary>
/// Reads and rewrites the Clear VST2 state stored in an OBS filter's base64 chunk setting.
/// </summary>
/// <remarks>
/// The OBS VST2 filter stores plugin state as an opaque binary chunk. Clear embeds a
/// <c>GoyoParameter</c> XML document inside that binary payload. This class edits only the XML
/// parameter values and preserves the original binary prefix and suffix.
/// </remarks>
internal sealed class ClearVstChunk
{
    private const string XML_START = "<?xml";
    private const string XML_END = "</GoyoParameter>";

    private readonly byte[] _originalBytes;
    private readonly int _xmlStart;
    private readonly int _xmlLength;
    private readonly XDocument _document;

    private ClearVstChunk(string settingsPropertyName, string chunkData, byte[] originalBytes, int xmlStart, int xmlLength, XDocument document)
    {
        SettingsPropertyName = settingsPropertyName;
        ChunkData = chunkData;
        _originalBytes = originalBytes;
        _xmlStart = xmlStart;
        _xmlLength = xmlLength;
        _document = document;
        Parameters = _document.Descendants("PARAM")
            .Select(parameter => new ClearVstParameter(
                parameter.Attribute("id")?.Value ?? string.Empty,
                ReadValue(parameter)))
            .Where(parameter => !string.IsNullOrWhiteSpace(parameter.Id))
            .ToArray();
    }

    /// <summary>
    /// Gets the OBS filter setting name that contained the chunk, usually <c>chunk_data</c>.
    /// </summary>
    public string SettingsPropertyName { get; }

    /// <summary>
    /// Gets the original base64 chunk read from OBS.
    /// </summary>
    public string ChunkData { get; }

    /// <summary>
    /// Gets the Clear XML parameters discovered in the chunk.
    /// </summary>
    public IReadOnlyList<ClearVstParameter> Parameters { get; }

    /// <summary>
    /// Attempts to parse an OBS filter settings object as a Clear VST chunk.
    /// </summary>
    /// <param name="settings">The <c>filterSettings</c> object returned by OBS WebSocket.</param>
    /// <param name="chunk">The parsed chunk when the filter contains Clear-style XML.</param>
    /// <returns><see langword="true" /> when the settings contain a recognizable Clear chunk.</returns>
    public static bool TryCreate(JObject settings, out ClearVstChunk? chunk)
    {
        chunk = null;
        JProperty? property = settings.Property("chunk_data", StringComparison.OrdinalIgnoreCase)
            ?? settings.Property("data_chunk", StringComparison.OrdinalIgnoreCase);
        string? chunk_data = property?.Value.Type == JTokenType.String ? property.Value.Value<string>() : null;
        if (string.IsNullOrWhiteSpace(chunk_data))
        {
            return false;
        }

        try
        {
            chunk = Create(property!.Name, chunk_data);
            return chunk.Parameters.Any(parameter => string.Equals(parameter.Id, "monoStereo", StringComparison.Ordinal))
                && chunk.Parameters.Count >= 4;
        }
        catch (Exception ex) when (ex is FormatException or System.Xml.XmlException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Parses a Clear VST chunk from OBS filter settings or throws when it is not present.
    /// </summary>
    /// <param name="settings">The OBS filter settings object.</param>
    /// <returns>A parsed Clear VST chunk.</returns>
    public static ClearVstChunk Create(JObject settings)
    {
        if (!TryCreate(settings, out ClearVstChunk? chunk))
        {
            throw new InvalidOperationException("Filter settings did not contain Clear-style XML chunk data.");
        }

        return chunk!;
    }

    private static ClearVstChunk Create(string propertyName, string chunkData)
    {
        byte[] bytes = Convert.FromBase64String(chunkData);
        int xml_start = IndexOf(bytes, Encoding.UTF8.GetBytes(XML_START));
        int xml_end = IndexOf(bytes, Encoding.UTF8.GetBytes(XML_END));
        if (xml_start < 0 || xml_end < xml_start)
        {
            throw new InvalidOperationException("Chunk data did not contain the expected Clear XML payload.");
        }

        byte[] xml_end_marker = Encoding.UTF8.GetBytes(XML_END);
        int xml_length = xml_end + xml_end_marker.Length - xml_start;
        string xml = Encoding.UTF8.GetString(bytes, xml_start, xml_length);
        return new ClearVstChunk(propertyName, chunkData, bytes, xml_start, xml_length, XDocument.Parse(xml));
    }

    /// <summary>
    /// Gets a Clear parameter value by XML parameter id.
    /// </summary>
    /// <param name="parameterId">The Clear XML <c>PARAM</c> id.</param>
    /// <returns>The parameter value, or <see langword="null" /> if it is not present.</returns>
    public double? GetParameterValue(string parameterId)
    {
        return Parameters.FirstOrDefault(parameter => string.Equals(parameter.Id, parameterId, StringComparison.Ordinal))?.Value;
    }

    /// <summary>
    /// Updates one Clear XML parameter and returns a rebuilt base64 chunk.
    /// </summary>
    /// <param name="parameterId">The Clear XML <c>PARAM</c> id to update.</param>
    /// <param name="value">The value to write using invariant culture.</param>
    /// <returns>A base64 VST chunk with the original binary wrapper preserved.</returns>
    public string SetParameterValue(string parameterId, double value)
    {
        XElement parameter = _document.Descendants("PARAM")
            .FirstOrDefault(item => string.Equals(item.Attribute("id")?.Value, parameterId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Clear VST parameter '{parameterId}' was not found.");

        parameter.SetAttributeValue("value", value.ToString("0.0###############", CultureInfo.InvariantCulture));

        byte[] prefix = _originalBytes[.._xmlStart];
        string updated_xml_text = _document.ToString(SaveOptions.DisableFormatting);
        if (_document.Declaration is not null && !updated_xml_text.StartsWith(XML_START, StringComparison.Ordinal))
        {
            updated_xml_text = _document.Declaration + updated_xml_text;
        }

        byte[] updated_xml = Encoding.UTF8.GetBytes(updated_xml_text);
        byte[] suffix = _originalBytes[(_xmlStart + _xmlLength)..];
        byte[] updated = new byte[prefix.Length + updated_xml.Length + suffix.Length];
        Buffer.BlockCopy(prefix, 0, updated, 0, prefix.Length);
        Buffer.BlockCopy(updated_xml, 0, updated, prefix.Length, updated_xml.Length);
        Buffer.BlockCopy(suffix, 0, updated, prefix.Length + updated_xml.Length, suffix.Length);
        return Convert.ToBase64String(updated);
    }

    private static double ReadValue(XElement parameter)
    {
        return double.TryParse(parameter.Attribute("value")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? value
            : 0;
    }

    private static int IndexOf(byte[] bytes, byte[] pattern)
    {
        for (int index = 0; index <= bytes.Length - pattern.Length; index++)
        {
            bool matches = true;
            for (int pattern_index = 0; pattern_index < pattern.Length; pattern_index++)
            {
                if (bytes[index + pattern_index] != pattern[pattern_index])
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return index;
            }
        }

        return -1;
    }
}

/// <summary>
/// Represents a single Clear XML <c>PARAM</c> entry from the decoded VST chunk.
/// </summary>
/// <param name="Id">The Clear parameter id.</param>
/// <param name="Value">The parsed parameter value.</param>
internal sealed record ClearVstParameter(string Id, double Value);
