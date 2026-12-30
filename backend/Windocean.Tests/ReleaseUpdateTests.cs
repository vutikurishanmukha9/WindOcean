using System.ComponentModel;
using Windocean;
using Xunit;

namespace Windocean.Tests;

public sealed class ReleaseUpdateTests
{
    [Fact]
    public void OpensTheProductInMicrosoftStore()
    {
        var opened = new List<Uri>();

        Assert.True(ReleaseUpdates.OpenMicrosoftStore(opened.Add));

        Assert.Equal("ms-windows-store://pdp/?ProductId=9PCLKHZ3RQBS", Assert.Single(opened).AbsoluteUri);
    }

    [Fact]
    public void OpensTheWebListingWhenTheStoreAppIsUnavailable()
    {
        var attempts = new List<Uri>();

        Assert.True(ReleaseUpdates.OpenMicrosoftStore(uri =>
        {
            attempts.Add(uri);
            if (uri.Scheme == "ms-windows-store") throw new Win32Exception(1155);
        }));

        Assert.Collection(attempts,
            uri => Assert.Equal("ms-windows-store", uri.Scheme),
            uri => Assert.Equal("https://apps.microsoft.com/detail/9PCLKHZ3RQBS", uri.AbsoluteUri));
    }

    [Fact]
    public void ReportsWhenNeitherListingCanOpen()
    {
        Assert.False(ReleaseUpdates.OpenMicrosoftStore(_ => throw new Win32Exception(1155)));
    }
}
