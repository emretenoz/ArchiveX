using ArchiveX.Application.Abstractions;

namespace ArchiveX.Infrastructure.Time;

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
