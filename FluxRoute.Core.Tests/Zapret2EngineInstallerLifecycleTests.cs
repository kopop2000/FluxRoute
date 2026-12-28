using FluxRoute.Services;
using Microsoft.Extensions.Logging;
using Moq;

namespace FluxRoute.Core.Tests;

public sealed class Zapret2EngineInstallerLifecycleTests
{
    [Fact]
    public async Task InstallAsync_RejectsCallsAfterDispose_AndDisposeIsIdempotent()
    {
        var installer = new Zapret2EngineInstaller(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<ILogger<Zapret2EngineInstaller>>());

        installer.Dispose();
        installer.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => installer.InstallAsync());
    }
}
