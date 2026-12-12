using System.Security.Cryptography;
using Proxy.Core;

namespace Proxy.Core.Tests;

public class HostKeyTests
{
    [Fact]
    public void MatchesOnlyThePinnedHostKey()
    {
        byte[] key = [1, 2, 3];
        var fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');

        Assert.True(HostKey.Matches(key, fingerprint));
        Assert.False(HostKey.Matches([1, 2, 4], fingerprint));
    }

    [Theory]
    [InlineData("MD5:abc")]
    [InlineData("SHA256:abc")]
    [InlineData("SHA256:!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!")]
    public void RejectsMalformedFingerprints(string fingerprint)
    {
        Assert.Throws<FormatException>(() => HostKey.Parse(fingerprint));
    }

    [Fact]
    public void RejectsNonCanonicalFingerprint()
    {
        var fingerprint = "SHA256:" + new string('A', 42) + "B";
        Assert.Throws<FormatException>(() => HostKey.Parse(fingerprint));
    }
}
