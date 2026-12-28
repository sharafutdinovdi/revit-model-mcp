using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;

namespace RevitModelMcp.Core.Control;

public static class ResultEnvelope
{
    public static bool TryReadFlags(string json, out bool success, out bool partial) =>
        TryRead(json, out success, out partial, out _);

    /// <summary>Reads how a request ended. The reason is the text that explains a failed or partial result.</summary>
    internal static bool TryRead(string json, out bool success, out bool partial, out string? reason)
    {
        success = false;
        partial = false;
        reason = null;
        string? error = null;
        string? message = null;
        if (!json.TrimEnd().EndsWith("}", StringComparison.Ordinal)) return false;
        try
        {
            using var reader = JsonReaderWriterFactory.CreateJsonReader(
                Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            if (reader.MoveToContent() != XmlNodeType.Element || reader.GetAttribute("type") != "object")
                return false;
            reader.ReadStartElement();
            var foundSuccess = false;
            var foundPartial = false;
            while (reader.MoveToContent() == XmlNodeType.Element)
            {
                if (reader.LocalName == "success" && !foundSuccess)
                {
                    success = reader.ReadElementContentAsString() == "true";
                    foundSuccess = true;
                }
                else if (reader.LocalName == "partial" && !foundPartial)
                {
                    partial = reader.ReadElementContentAsString() == "true";
                    foundPartial = true;
                }
                else if (reader.LocalName == "error" && error is null && reader.GetAttribute("type") == "string")
                {
                    error = reader.ReadElementContentAsString();
                }
                else if (reader.LocalName == "message" && message is null && reader.GetAttribute("type") == "string")
                {
                    message = reader.ReadElementContentAsString();
                }
                else
                {
                    reader.Skip();
                }
            }

            reader.ReadEndElement();
            if (!success) reason = ChooseReason(error, message);
            return reader.MoveToContent() == XmlNodeType.None;
        }
        catch (Exception exception) when (exception is XmlException or SerializationException)
        {
            success = false;
            partial = false;
            reason = null;
            return false;
        }
    }

    /// <summary>An error can be a short code such as approval_expired. The message then explains it.</summary>
    internal static string? ChooseReason(string? error, string? message)
    {
        if (string.IsNullOrWhiteSpace(error)) return string.IsNullOrWhiteSpace(message) ? null : message;
        return error!.Contains(' ') || string.IsNullOrWhiteSpace(message) ? error : message;
    }
}
