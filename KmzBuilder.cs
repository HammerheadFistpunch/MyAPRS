using System.Globalization;
using System.IO.Compression;
using System.Xml;
using Microsoft.VisualBasic.FileIO;

namespace MyAPRS;

internal static class KmzBuilder
{
    internal static int Export(string callsign, DateTimeOffset start, DateTimeOffset end, string output) =>
        Save(output, temporary =>
        {
            using var file = new FileStream(temporary, FileMode.CreateNew);
            using var zip = new ZipArchive(file, ZipArchiveMode.Create);
            using var stream = zip.CreateEntry("doc.kml").Open();
            return WriteKml(callsign, start, end, stream);
        }, requireTrack: true);

    internal static int ExportKml(string callsign, DateTimeOffset start, DateTimeOffset end, string output) =>
        Save(output, temporary =>
        {
            using var stream = new FileStream(temporary, FileMode.CreateNew);
            return WriteKml(callsign, start, end, stream);
        }, requireTrack: true);

    internal static int ExportCsv(string callsign, DateTimeOffset start, DateTimeOffset end, string output) =>
        Save(output, temporary =>
        {
            using var file = new FileStream(temporary, FileMode.CreateNew);
            using var writer = new StreamWriter(file);
            writer.WriteLine("time,lasttime,lat,lng,speed,course,altitude,comment");
            int count = 0;
            using var csv = OpenCsv(callsign);
            while (!csv.EndOfData)
            {
                string[]? fields = ReadRow(csv, start, end);
                if (fields is null) continue;
                writer.WriteLine(string.Join(",", fields.Select(EscapeCsv)));
                count++;
            }
            return count;
        }, requireTrack: false);

    private static int Save(string output, Func<string, int> write, bool requireTrack)
    {
        string temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            int count = write(temporary);
            if (requireTrack && count < 2)
                throw new InvalidDataException("A KML track needs at least two positions in the selected date range.");
            File.Move(temporary, output, overwrite: true);
            return count;
        }
        finally { File.Delete(temporary); }
    }

    private static TextFieldParser OpenCsv(string callsign) =>
        new(Archive.OpenShared(Archive.LogPath(callsign))) { Delimiters = new[] { "," } };

    private static string[]? ReadRow(TextFieldParser csv, DateTimeOffset start, DateTimeOffset end)
    {
        string[]? fields;
        try { fields = csv.ReadFields(); }
        catch (MalformedLineException) { return null; }
        return fields is { Length: >= 7 } &&
            DateTimeOffset.TryParse(fields[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var timestamp) &&
            timestamp >= start && timestamp < end ? fields : null;
    }

    private static int WriteKml(string callsign, DateTimeOffset start, DateTimeOffset end, Stream stream)
    {
        int count = 0;
        using var csv = OpenCsv(callsign);
        using var xml = XmlWriter.Create(stream, new XmlWriterSettings { CloseOutput = false });
        const string kml = "http://www.opengis.net/kml/2.2";
        xml.WriteStartElement("kml", kml);
        xml.WriteStartElement("Document", kml);
        xml.WriteElementString("name", kml, $"{callsign} APRS Track");
        xml.WriteStartElement("Placemark", kml);
        xml.WriteStartElement("LineString", kml);
        xml.WriteElementString("altitudeMode", kml, "absolute");
        xml.WriteStartElement("coordinates", kml);
        while (!csv.EndOfData)
        {
            string[]? fields = ReadRow(csv, start, end);
            if (fields is null ||
                !Number(fields[2], out double latitude) || latitude is < -90 or > 90 ||
                !Number(fields[3], out double longitude) || longitude is < -180 or > 180 ||
                !Number(fields[6], out double altitude)) continue;
            xml.WriteString(FormattableString.Invariant($"{longitude},{latitude},{altitude}\n"));
            count++;
        }
        xml.WriteEndDocument();
        return count;
    }

    private static string EscapeCsv(string field) =>
        field.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + field.Replace("\"", "\"\"") + "\"" : field;

    private static bool Number(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
}
