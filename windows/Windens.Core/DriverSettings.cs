using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Windens.Core;

/// <summary>Virtual Display Driver の設定ファイル(vdd_settings.xml)。</summary>
public static class DriverSettings
{
    /// <summary>解像度を加えた内容を返す。既にあれば null。壊れていれば XmlException か InvalidDataException。</summary>
    public static byte[]? AddResolution(byte[] xml, int width, int height)
    {
        var document = XDocument.Load(new MemoryStream(xml), LoadOptions.PreserveWhitespace);
        if (document.Root is not { Name.LocalName: "vdd_settings" } root) throw new InvalidDataException("not a driver settings file");
        if (root.Element("resolutions") is not { } list) root.Add(list = new XElement("resolutions"));
        static int? Number(XElement e, string name) => int.TryParse(e.Element(name)?.Value, CultureInfo.InvariantCulture, out var n) ? n : null;
        if (list.Elements("resolution").Any(e => Number(e, "width") == width && Number(e, "height") == height)) return null;
        list.Add(new XElement("resolution",
            new XElement("width", width), new XElement("height", height), new XElement("refresh_rate", 60)));
        using var output = new MemoryStream();
        using (var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true)) document.Save(writer, SaveOptions.DisableFormatting);
        return output.ToArray();
    }
}
