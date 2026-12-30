using System.Text;
using System.Security.AccessControl;
using System.Security.Principal;
using Proxy.ConfigurationUpdater;

namespace Proxy.Core.Tests;

public sealed class ConfigurationUpdateTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"proxy-configuration-{Guid.NewGuid():N}");
    private string Target => Path.Combine(_directory, "connection.json");

    public ConfigurationUpdateTests()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "Proxy.Tray.exe"), "unchanged executable");
        File.WriteAllText(Target, "original configuration");
    }

    [Fact]
    public void ReplacesOnlyConfigurationAndLeavesNoTemporaryFiles()
    {
        var binary = Path.Combine(_directory, "Proxy.Tray.exe");
        var previousTimestamp = File.GetLastWriteTimeUtc(binary);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("""{"profiles":[]}"""));
        ConfigurationUpdate.Apply(_directory, payload);
        Assert.Equal("""{"profiles":[]}""", File.ReadAllText(Target));
        Assert.Equal("unchanged executable", File.ReadAllText(binary));
        Assert.Equal(previousTimestamp, File.GetLastWriteTimeUtc(binary));
        Assert.Equal(2, Directory.GetFiles(_directory).Length);
    }

    [Fact]
    public void FailedPayloadReadPreservesInstalledFileAndRemovesTemporaryFile()
    {
        using var payload = new FailingPayload();
        Assert.Throws<IOException>(() => ConfigurationUpdate.Apply(_directory, payload));
        Assert.Equal("original configuration", File.ReadAllText(Target));
        Assert.Equal(2, Directory.GetFiles(_directory).Length);
    }

    [Fact]
    public void ReplacementPreservesInstalledAccessRules()
    {
        var target = new FileInfo(Target);
        var before = target.GetAccessControl();
        before.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
        target.SetAccessControl(before);
        before = target.GetAccessControl();
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("""{"profiles":[]}"""));
        ConfigurationUpdate.Apply(_directory, payload);
        var after = target.GetAccessControl();
        Assert.Equal(before.AreAccessRulesProtected, after.AreAccessRulesProtected);
        Assert.Equal(Rules(before), Rules(after));

        static string[] Rules(FileSecurity security) =>
            security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Select(rule => $"{rule.IdentityReference.Value}|{rule.FileSystemRights}|{rule.AccessControlType}|" +
                    $"{rule.InheritanceFlags}|{rule.PropagationFlags}|{rule.IsInherited}").ToArray();
    }

    [Fact]
    public void LockedTargetPreservesInstalledFileAndRemovesTemporaryFile()
    {
        using (var locked = new FileStream(Target, FileMode.Open, FileAccess.Read, FileShare.None))
        using (var payload = new MemoryStream([1, 2, 3]))
            Assert.Throws<IOException>(() => ConfigurationUpdate.Apply(_directory, payload));
        Assert.Equal("original configuration", File.ReadAllText(Target));
        Assert.Equal(2, Directory.GetFiles(_directory).Length);
    }

    [Theory]
    [InlineData("Proxy.Tray.exe")]
    [InlineData("connection.json")]
    public void RefusesIncompleteInstallation(string missing)
    {
        File.Delete(Path.Combine(_directory, missing));
        using var payload = new MemoryStream([1, 2, 3]);
        Assert.ThrowsAny<Exception>(() => ConfigurationUpdate.Apply(_directory, payload));
        Assert.Single(Directory.GetFiles(_directory));
        if (missing != "connection.json")
            Assert.Equal("original configuration", File.ReadAllText(Target));
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative")]
    [InlineData(@"C:relative")]
    [InlineData(@"\relative")]
    [InlineData(@"\\server\share")]
    public void RefusesNonLocalOrNonAbsoluteDestinations(string directory)
    {
        Assert.Throws<InvalidOperationException>(() => ConfigurationUpdate.RequireInstallation(directory));
    }

    private sealed class FailingPayload : MemoryStream
    {
        public override void CopyTo(Stream destination, int bufferSize)
        {
            destination.WriteByte(1);
            throw new IOException("Synthetic read failure.");
        }
    }

    public void Dispose()
    {
        foreach (var file in Directory.GetFiles(_directory))
            File.Delete(file);
        Directory.Delete(_directory);
    }
}
