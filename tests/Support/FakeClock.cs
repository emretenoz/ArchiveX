using ArchiveX.Application.Abstractions;

namespace ArchiveX.Tests.Support;

public sealed class FakeClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = now;
}
