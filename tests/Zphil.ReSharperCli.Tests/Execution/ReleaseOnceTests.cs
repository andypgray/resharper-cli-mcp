using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;

namespace Zphil.ReSharperCli.Tests.Execution;

/// <summary>Pins the <see cref="ReleaseOnce" /> guard itself, apart from any holder that releases through it.</summary>
public sealed class ReleaseOnceTests
{
    [Fact]
    public void Dispose_CalledTwice_ReleasesOnce()
    {
        var released = 0;
        ReleaseOnce handle = new(() => released++);

        handle.Dispose();
        handle.Dispose();

        released.ShouldBe(1);
    }

    [Fact]
    public void Dispose_RacedFromManyThreads_ReleasesOnce()
    {
        var released = 0;
        ReleaseOnce handle = new(() => Interlocked.Increment(ref released));

        Parallel.For(0, 64, _ => handle.Dispose());

        released.ShouldBe(1);
    }
}