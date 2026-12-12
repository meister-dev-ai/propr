// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Common;

public sealed class ProviderCredentialScopeTests
{
    private const string Origin = "https://scm.example.com";
    private const string Installation = "https://scm.example.com/gitlab";

    [Theory]
    [InlineData("https://scm.example.com/")]
    [InlineData("https://scm.example.com/team/repo/merge_requests/1")]
    [InlineData("https://SCM.example.com:443/api/v4/projects/1")]
    public void AnAddressOnTheOriginLiesWithinTheScopeOfTheOrigin(string address)
    {
        Assert.True(ProviderCredentialScope.Contains(new Uri(Origin), new Uri(address)));
    }

    [Theory]
    [InlineData("https://other.example.com/api/v4/projects/1")]
    [InlineData("https://scm.example.com.example.net/api/v4/projects/1")]
    [InlineData("https://scm.example.com:8443/api/v4/projects/1")]
    [InlineData("http://scm.example.com/api/v4/projects/1")]
    [InlineData("https://scm.example.com/api/v4/..;/admin")]
    [InlineData("https://scm.example.com/api/v4/%5Cadmin")]
    public void AnAddressOnAnotherOriginOrWithADotSegmentOrABackslashLiesOutsideTheScopeOfTheOrigin(string address)
    {
        Assert.False(ProviderCredentialScope.Contains(new Uri(Origin), new Uri(address)));
    }

    [Theory]
    [InlineData("https://scm.example.com/gitlab")]
    [InlineData("https://scm.example.com/gitlab/api/v4/projects/1")]
    [InlineData("https://SCM.example.com:443/gitlab/team/repo/uploads/a/screen.png")]
    public void AnAddressAtOrBelowTheInstallationPathLiesWithinItsScope(string address)
    {
        Assert.True(ProviderCredentialScope.Contains(new Uri(Installation), new Uri(address)));
    }

    // An installation under a path shares its origin with other applications, and none of them receives the credentials
    // of the connection, also not through an encoded or a dot segment that a server resolves to a sibling path.
    [Theory]
    [InlineData("https://scm.example.com/other-app/screen.png")]
    [InlineData("https://scm.example.com/gitlab-other/screen.png")]
    [InlineData("https://scm.example.com/GITLAB/team/repo/screen.png")]
    [InlineData("https://scm.example.com/gitlab/%2e%2e/other-app/screen.png")]
    [InlineData("https://scm.example.com/gitlab/..%2Fother-app/screen.png")]
    [InlineData("https://scm.example.com/gitlab/..;/other-app/screen.png")]
    [InlineData("https://scm.example.com/gitlab/%5C..%5Cother-app/screen.png")]
    [InlineData("https://images.example.net/gitlab/screen.png")]
    public void AnAddressOutsideTheInstallationPathLiesOutsideItsScope(string address)
    {
        Assert.False(ProviderCredentialScope.Contains(new Uri(Installation), new Uri(address)));
    }

    [Fact]
    public void ARelativeAddressLiesOutsideEveryScope()
    {
        Assert.False(ProviderCredentialScope.Contains(new Uri(Origin), new Uri("/api/v4/projects/1", UriKind.Relative)));
    }
}
