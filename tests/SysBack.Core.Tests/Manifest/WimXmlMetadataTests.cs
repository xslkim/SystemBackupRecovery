using System.Text;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using Xunit;

namespace SysBack.Core.Tests.Manifest;

public sealed class WimXmlMetadataTests
{
    private static readonly Guid SampleBackupId = Guid.Parse("11111111-2222-4333-8444-555555555555");

    [Fact]
    public void ParseAndValidate_ValidWimXmlWithUtf16LeBom_MatchesManifest()
    {
        BackupManifest manifest = BackupManifestSerializerTests.CreateValidOnlineManifest();
        string xml = $$"""
        <WIM>
          <TOTALBYTES>15032385536</TOTALBYTES>
          <IMAGE INDEX="1">
            <NAME>SysBack-windows</NAME>
            <DESCRIPTION>Windows System Volume</DESCRIPTION>
            <FILECOUNT>142500</FILECOUNT>
            <TOTALBYTES>32212254720</TOTALBYTES>
            {{WimXmlMetadata.CreateSysBackElementXml(SampleBackupId, ImageRole.Windows, 1)}}
          </IMAGE>
          <IMAGE INDEX="2">
            <NAME>SysBack-esp</NAME>
            <FILECOUNT>95</FILECOUNT>
            <TOTALBYTES>38797312</TOTALBYTES>
            {{WimXmlMetadata.CreateSysBackElementXml(SampleBackupId, ImageRole.Esp, 2)}}
          </IMAGE>
          <IMAGE INDEX="3">
            <NAME>SysBack-winre</NAME>
            <FILECOUNT>12</FILECOUNT>
            <TOTALBYTES>618659840</TOTALBYTES>
            {{WimXmlMetadata.CreateSysBackElementXml(SampleBackupId, ImageRole.WinRe, 3)}}
          </IMAGE>
        </WIM>
        """;

        byte[] preamble = Encoding.Unicode.GetPreamble();
        byte[] body = Encoding.Unicode.GetBytes(xml);
        byte[] rawBytes = [.. preamble, .. body];

        WimXmlDocument parsed = WimXmlMetadata.Parse(rawBytes);
        Assert.Equal(3, parsed.Images.Count);
        Assert.Equal(ImageRole.Windows, parsed.Images[0].Role);
        Assert.Equal(ImageRole.Esp, parsed.Images[1].Role);
        Assert.Equal(ImageRole.WinRe, parsed.Images[2].Role);

        WimXmlMetadata.ValidateAgainstManifest(manifest, parsed);
    }

    [Fact]
    public void Parse_XmlWithDtd_ThrowsBackupInvalid()
    {
        const string xmlWithDtd = """
        <!DOCTYPE WIM [
          <!ENTITY xxe SYSTEM "file:///C:/Windows/win.ini">
        ]>
        <WIM>
          <IMAGE INDEX="1">
            <NAME>&xxe;</NAME>
          </IMAGE>
        </WIM>
        """;

        var ex = Assert.Throws<SysBackException>(() => WimXmlMetadata.Parse(xmlWithDtd));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void ValidateAgainstManifest_MismatchedBackupId_ThrowsBackupInvalid()
    {
        BackupManifest manifest = BackupManifestSerializerTests.CreateValidOnlineManifest();
        Guid wrongId = Guid.Parse("99999999-2222-4333-8444-555555555555");
        string xml = $$"""
        <WIM>
          <IMAGE INDEX="1">
            {{WimXmlMetadata.CreateSysBackElementXml(wrongId, ImageRole.Windows, 1)}}
          </IMAGE>
          <IMAGE INDEX="2">
            {{WimXmlMetadata.CreateSysBackElementXml(wrongId, ImageRole.Esp, 2)}}
          </IMAGE>
          <IMAGE INDEX="3">
            {{WimXmlMetadata.CreateSysBackElementXml(wrongId, ImageRole.WinRe, 3)}}
          </IMAGE>
        </WIM>
        """;

        WimXmlDocument parsed = WimXmlMetadata.Parse(xml);
        var ex = Assert.Throws<SysBackException>(() => WimXmlMetadata.ValidateAgainstManifest(manifest, parsed));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Parse_ConflictingBackupIdsAcrossImages_ThrowsBackupInvalid()
    {
        Guid wrongId = Guid.Parse("99999999-2222-4333-8444-555555555555");
        string xml = $$"""
        <WIM>
          <IMAGE INDEX="1">
            {{WimXmlMetadata.CreateSysBackElementXml(wrongId, ImageRole.Windows, 1)}}
          </IMAGE>
          <IMAGE INDEX="2">
            {{WimXmlMetadata.CreateSysBackElementXml(SampleBackupId, ImageRole.Esp, 2)}}
          </IMAGE>
        </WIM>
        """;

        var ex = Assert.Throws<SysBackException>(() => WimXmlMetadata.Parse(xml));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Parse_ExcessiveXmlDepth_ThrowsBackupInvalid()
    {
        var sb = new StringBuilder("<WIM><IMAGE INDEX=\"1\">");
        for (int i = 0; i < 20; i++)
        {
            sb.Append("<NEST>");
        }

        sb.Append('x');
        for (int i = 0; i < 20; i++)
        {
            sb.Append("</NEST>");
        }

        sb.Append("</IMAGE></WIM>");

        var ex = Assert.Throws<SysBackException>(() => WimXmlMetadata.Parse(sb.ToString()));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void ValidateAgainstManifest_ImageCountMismatch_ThrowsBackupInvalid()
    {
        BackupManifest manifest = BackupManifestSerializerTests.CreateValidOnlineManifest();
        string xml = $$"""
        <WIM>
          <IMAGE INDEX="1">
            {{WimXmlMetadata.CreateSysBackElementXml(SampleBackupId, ImageRole.Windows, 1)}}
          </IMAGE>
          <IMAGE INDEX="2">
            {{WimXmlMetadata.CreateSysBackElementXml(SampleBackupId, ImageRole.Esp, 2)}}
          </IMAGE>
        </WIM>
        """;

        WimXmlDocument parsed = WimXmlMetadata.Parse(xml);
        var ex = Assert.Throws<SysBackException>(() => WimXmlMetadata.ValidateAgainstManifest(manifest, parsed));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Parse_ImageCountOrDuplicateRoleConflict_ThrowsBackupInvalid()
    {
        string xml = $$"""
        <WIM>
          <IMAGE INDEX="1">
            {{WimXmlMetadata.CreateSysBackElementXml(SampleBackupId, ImageRole.Windows, 1)}}
          </IMAGE>
          <IMAGE INDEX="2">
            {{WimXmlMetadata.CreateSysBackElementXml(SampleBackupId, ImageRole.Esp, 2)}}
          </IMAGE>
          <IMAGE INDEX="3">
            {{WimXmlMetadata.CreateSysBackElementXml(SampleBackupId, ImageRole.Esp, 3)}}
          </IMAGE>
        </WIM>
        """;

        var ex = Assert.Throws<SysBackException>(() => WimXmlMetadata.Parse(xml));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }
}
