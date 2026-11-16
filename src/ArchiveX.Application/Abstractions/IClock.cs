namespace ArchiveX.Application.Abstractions;

/// <summary>Time source abstraction so time-dependent logic is testable.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}
