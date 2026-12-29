using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using SysBack.Core.Diagnostics;

namespace SysBack.Core.Manifest;

/// <summary>WIM XML 文档解析结果（§3.2）。</summary>
public sealed record WimXmlDocument
{
    public long? TotalBytes { get; init; }

    public required IReadOnlyList<WimXmlImageEntry> Images { get; init; }
}

/// <summary>WIM XML 中单个 IMAGE 节点的校验元数据。</summary>
public sealed record WimXmlImageEntry
{
    public required int Index { get; init; }

    public required Guid BackupId { get; init; }

    public required ImageRole Role { get; init; }

    public string? Name { get; init; }

    public string? Description { get; init; }

    public long? FileCount { get; init; }

    public long? TotalBytes { get; init; }
}

/// <summary>
/// WIM XML 元数据的安全生成、解析与跨文件校验（§3.2、T10）。
/// 严格禁用 DTD 与外部实体，限制文档长度、嵌套深度与映像数量。
/// </summary>
public static class WimXmlMetadata
{
    public const int MaxXmlBytes = 512 * 1024;
    public const int MaxXmlCharacters = 256 * 1024;
    public const int MaxXmlDepth = 16;
    public const int MaxImages = 3;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Le = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);

    /// <summary>生成写入 WIM IMAGE 节点内的 <c>&lt;SYSBACK&gt;</c> 元数据 XML 片段。</summary>
    public static string CreateSysBackElementXml(Guid backupId, ImageRole role, int index)
    {
        if (backupId == Guid.Empty)
        {
            throw BackupManifestSerializer.CreateInvalid("WIM XML backupId cannot be empty.");
        }

        if (index < 1 || index > MaxImages)
        {
            throw BackupManifestSerializer.CreateInvalid($"WIM XML image index {index} is out of range.");
        }

        string roleText = BackupManifestSerializer.FormatImageRole(role);
        var element = new XElement(
            "SYSBACK",
            new XElement("BACKUPID", backupId.ToString("D")),
            new XElement("ROLE", roleText),
            new XElement("INDEX", index.ToString(CultureInfo.InvariantCulture)));

        return element.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>从原始字节（支持 WIMGAPI UTF-16LE BOM 或 UTF-8）安全解析 WIM XML。</summary>
    public static WimXmlDocument Parse(ReadOnlySpan<byte> rawXmlBytes)
    {
        if (rawXmlBytes.IsEmpty)
        {
            throw BackupManifestSerializer.CreateInvalid("WIM XML byte payload is empty.");
        }

        if (rawXmlBytes.Length > MaxXmlBytes)
        {
            throw BackupManifestSerializer.CreateInvalid($"WIM XML exceeds {MaxXmlBytes} bytes.");
        }

        string xmlText;
        try
        {
            if (rawXmlBytes.Length >= 2 && rawXmlBytes[0] == 0xFF && rawXmlBytes[1] == 0xFE)
            {
                ReadOnlySpan<byte> body = rawXmlBytes[2..];
                if (body.Length % 2 != 0)
                {
                    throw BackupManifestSerializer.CreateInvalid("UTF-16LE WIM XML has odd byte length.");
                }

                xmlText = StrictUtf16Le.GetString(body);
            }
            else if (rawXmlBytes.Length >= 3 && rawXmlBytes[0] == 0xEF && rawXmlBytes[1] == 0xBB && rawXmlBytes[2] == 0xBF)
            {
                xmlText = StrictUtf8.GetString(rawXmlBytes[3..]);
            }
            else
            {
                xmlText = StrictUtf8.GetString(rawXmlBytes);
            }
        }
        catch (DecoderFallbackException ex)
        {
            throw BackupManifestSerializer.CreateInvalid("WIM XML contains invalid character encoding.", ex);
        }

        if (xmlText.EndsWith('\0'))
        {
            xmlText = xmlText.TrimEnd('\0');
        }

        return Parse(xmlText);
    }

    /// <summary>安全解析 WIM XML 字符串，禁用 DTD 与外部实体。</summary>
    public static WimXmlDocument Parse(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            throw BackupManifestSerializer.CreateInvalid("WIM XML is empty.");
        }

        if (xml.Length > MaxXmlCharacters)
        {
            throw BackupManifestSerializer.CreateInvalid($"WIM XML exceeds {MaxXmlCharacters} characters.");
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlCharacters,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
        };

        XDocument doc;
        try
        {
            using var stringReader = new StringReader(xml);
            using var xmlReader = XmlReader.Create(stringReader, settings);
            doc = LoadCheckingDepth(xmlReader);
        }
        catch (SysBackException)
        {
            throw;
        }
        catch (XmlException ex)
        {
            throw BackupManifestSerializer.CreateInvalid($"Invalid or prohibited WIM XML: {ex.Message}", ex);
        }

        XElement root = doc.Root ?? throw BackupManifestSerializer.CreateInvalid("WIM XML has no root element.");
        if (!string.Equals(root.Name.LocalName, "WIM", StringComparison.OrdinalIgnoreCase))
        {
            throw BackupManifestSerializer.CreateInvalid("WIM XML root element must be <WIM>.");
        }

        long? wimTotalBytes = ParseOptionalNonNegativeInt64(FindChildIgnoreCase(root, "TOTALBYTES"), "WIM/TOTALBYTES");
        List<XElement> imageElements = root.Elements()
            .Where(e => string.Equals(e.Name.LocalName, "IMAGE", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (imageElements.Count is < 1 or > MaxImages)
        {
            throw BackupManifestSerializer.CreateInvalid($"WIM XML must contain between 1 and {MaxImages} <IMAGE> elements.");
        }

        var entries = new List<WimXmlImageEntry>(imageElements.Count);
        var seenIndices = new HashSet<int>();
        var seenRoles = new HashSet<ImageRole>();
        Guid? commonBackupId = null;

        foreach (XElement imageElem in imageElements)
        {
            XAttribute? indexAttr = imageElem.Attributes()
                .FirstOrDefault(a => string.Equals(a.Name.LocalName, "INDEX", StringComparison.OrdinalIgnoreCase));
            if (indexAttr is null
                || !int.TryParse(indexAttr.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int attrIndex)
                || attrIndex < 1)
            {
                throw BackupManifestSerializer.CreateInvalid("WIM <IMAGE> element is missing a valid positive INDEX attribute.");
            }

            XElement sysBackElem = FindChildIgnoreCase(imageElem, "SYSBACK")
                ?? throw BackupManifestSerializer.CreateInvalid($"WIM <IMAGE INDEX=\"{attrIndex}\"> is missing <SYSBACK> metadata.");

            string backupIdRaw = ReadRequiredElementValue(sysBackElem, "BACKUPID", maxLength: 36);
            if (!Guid.TryParseExact(backupIdRaw, "D", out Guid backupId) || backupId == Guid.Empty)
            {
                throw BackupManifestSerializer.CreateInvalid("WIM <SYSBACK><BACKUPID> is invalid.");
            }

            string roleRaw = ReadRequiredElementValue(sysBackElem, "ROLE", maxLength: 16);
            ImageRole role = BackupManifestSerializer.ParseImageRole(roleRaw);

            string sysBackIndexRaw = ReadRequiredElementValue(sysBackElem, "INDEX", maxLength: 8);
            if (!int.TryParse(sysBackIndexRaw, NumberStyles.None, CultureInfo.InvariantCulture, out int metaIndex)
                || metaIndex != attrIndex)
            {
                throw BackupManifestSerializer.CreateInvalid("WIM <IMAGE INDEX> conflicts with <SYSBACK><INDEX>.");
            }

            if (!seenIndices.Add(attrIndex))
            {
                throw BackupManifestSerializer.CreateInvalid($"Duplicate WIM image index {attrIndex}.");
            }

            if (!seenRoles.Add(role))
            {
                throw BackupManifestSerializer.CreateInvalid($"Duplicate WIM image role '{role}'.");
            }

            if (commonBackupId is null)
            {
                commonBackupId = backupId;
            }
            else if (commonBackupId.Value != backupId)
            {
                throw BackupManifestSerializer.CreateInvalid("Conflicting backupId values across images inside WIM XML.");
            }

            entries.Add(new WimXmlImageEntry
            {
                Index = attrIndex,
                BackupId = backupId,
                Role = role,
                Name = ReadOptionalElementValue(imageElem, "NAME", maxLength: 256),
                Description = ReadOptionalElementValue(imageElem, "DESCRIPTION", maxLength: 512),
                FileCount = ParseOptionalNonNegativeInt64(FindChildIgnoreCase(imageElem, "FILECOUNT"), "IMAGE/FILECOUNT"),
                TotalBytes = ParseOptionalNonNegativeInt64(FindChildIgnoreCase(imageElem, "TOTALBYTES"), "IMAGE/TOTALBYTES"),
            });
        }

        entries.Sort((a, b) => a.Index.CompareTo(b.Index));
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Index != i + 1)
            {
                throw BackupManifestSerializer.CreateInvalid("WIM XML image indices must be contiguous starting at 1.");
            }
        }

        if (entries[0].Role != ImageRole.Windows)
        {
            throw BackupManifestSerializer.CreateInvalid("WIM XML image 1 must have role 'windows'.");
        }

        return new WimXmlDocument
        {
            TotalBytes = wimTotalBytes,
            Images = entries,
        };
    }

    /// <summary>核对已解析的 WIM XML 描述与备份清单不存在任何跨文件矛盾（§3.2）。</summary>
    public static void ValidateAgainstManifest(BackupManifest manifest, WimXmlDocument wimXml)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(wimXml);

        BackupManifestSerializer.Validate(manifest);

        if (wimXml.Images.Count != manifest.Images.Count)
        {
            throw BackupManifestSerializer.CreateInvalid(
                $"WIM image count ({wimXml.Images.Count}) does not match manifest image count ({manifest.Images.Count}).");
        }

        for (int i = 0; i < manifest.Images.Count; i++)
        {
            ManifestImage expected = manifest.Images[i];
            WimXmlImageEntry actual = wimXml.Images[i];

            if (actual.Index != expected.Index)
            {
                throw BackupManifestSerializer.CreateInvalid(
                    $"WIM image index {actual.Index} does not match manifest index {expected.Index}.");
            }

            if (actual.BackupId != manifest.BackupId)
            {
                throw BackupManifestSerializer.CreateInvalid(
                    $"WIM image {actual.Index} backupId does not match manifest backupId.");
            }

            if (actual.Role != expected.Role)
            {
                throw BackupManifestSerializer.CreateInvalid(
                    $"WIM image {actual.Index} role '{actual.Role}' does not match manifest role '{expected.Role}'.");
            }

            if (actual.FileCount is long xmlFileCount && xmlFileCount != expected.FileCount)
            {
                throw BackupManifestSerializer.CreateInvalid(
                    $"WIM image {actual.Index} FILECOUNT ({xmlFileCount}) conflicts with manifest fileCount ({expected.FileCount}).");
            }
        }
    }

    private static XDocument LoadCheckingDepth(XmlReader reader)
    {
        var guardedReader = new DepthGuardedXmlReader(reader, MaxXmlDepth);
        return XDocument.Load(guardedReader, LoadOptions.None);
    }

    private static XElement? FindChildIgnoreCase(XElement parent, string localName) =>
        parent.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase));

    private static string ReadRequiredElementValue(XElement parent, string localName, int maxLength)
    {
        XElement elem = FindChildIgnoreCase(parent, localName)
            ?? throw BackupManifestSerializer.CreateInvalid($"Missing required XML element <{localName}>.");
        string val = elem.Value;
        if (string.IsNullOrWhiteSpace(val) || val.Length > maxLength)
        {
            throw BackupManifestSerializer.CreateInvalid($"XML element <{localName}> is empty or exceeds {maxLength} chars.");
        }

        return val;
    }

    private static string? ReadOptionalElementValue(XElement parent, string localName, int maxLength)
    {
        XElement? elem = FindChildIgnoreCase(parent, localName);
        if (elem is null)
        {
            return null;
        }

        if (elem.Value.Length > maxLength)
        {
            throw BackupManifestSerializer.CreateInvalid($"XML element <{localName}> exceeds {maxLength} chars.");
        }

        return elem.Value;
    }

    private static long? ParseOptionalNonNegativeInt64(XElement? elem, string fieldName)
    {
        if (elem is null)
        {
            return null;
        }

        if (!long.TryParse(elem.Value, NumberStyles.None, CultureInfo.InvariantCulture, out long val) || val < 0)
        {
            throw BackupManifestSerializer.CreateInvalid($"XML element <{fieldName}> is not a valid non-negative Int64.");
        }

        return val;
    }

    private sealed class DepthGuardedXmlReader(XmlReader inner, int maxDepth) : XmlReader
    {
        public override bool Read()
        {
            bool moved = inner.Read();
            if (moved && inner.Depth > maxDepth)
            {
                throw BackupManifestSerializer.CreateInvalid($"WIM XML exceeds maximum nesting depth {maxDepth}.");
            }

            return moved;
        }

        public override XmlNodeType NodeType => inner.NodeType;
        public override string LocalName => inner.LocalName;
        public override string NamespaceURI => inner.NamespaceURI;
        public override string Prefix => inner.Prefix;
        public override string Value => inner.Value;
        public override int Depth => inner.Depth;
        public override string BaseURI => inner.BaseURI;
        public override bool IsEmptyElement => inner.IsEmptyElement;
        public override int AttributeCount => inner.AttributeCount;
        public override bool EOF => inner.EOF;
        public override ReadState ReadState => inner.ReadState;
        public override XmlNameTable NameTable => inner.NameTable;
        public override string GetAttribute(string name) => inner.GetAttribute(name) ?? string.Empty;
        public override string GetAttribute(string name, string? namespaceURI) => inner.GetAttribute(name, namespaceURI) ?? string.Empty;
        public override string GetAttribute(int i) => inner.GetAttribute(i);
        public override bool MoveToAttribute(string name) => inner.MoveToAttribute(name);
        public override bool MoveToAttribute(string name, string? ns) => inner.MoveToAttribute(name, ns);
        public override bool MoveToFirstAttribute() => inner.MoveToFirstAttribute();
        public override bool MoveToNextAttribute() => inner.MoveToNextAttribute();
        public override bool MoveToElement() => inner.MoveToElement();
        public override string? LookupNamespace(string prefix) => inner.LookupNamespace(prefix);
        public override void ResolveEntity() => inner.ResolveEntity();
        public override bool ReadAttributeValue() => inner.ReadAttributeValue();
    }
}
