using System.Reflection;
using System.Runtime.ExceptionServices;
using ArchiveX.App;
using ArchiveX.App.Services;
using ArchiveX.Application;
using ArchiveX.Indexing;
using ArchiveX.Preview;
using ArchiveX.Storage;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Presentation.Tests.Support;

/// <summary>
/// The app's composition (real SQLite library, real storage, indexing, preview and job services, and the same
/// <see cref="PresentationServiceCollectionExtensions.AddArchiveXPresentation"/> registrations) with plain .NET fakes for the
/// WinUI seams. Each host owns an isolated temp directory; nothing touches the real ArchiveX data folder.
/// </summary>
public sealed class PresentationHost : IDisposable
{
    private PresentationHost(TestLibrary library, ResourceFileLocalizer localizer, InlineDispatcher dispatcher, FakeImageFactory images, RecordingAnnouncer announcer)
    {
        Announcer = announcer;
        Library = library;
        Localizer = localizer;
        Dispatcher = dispatcher;
        Images = images;
    }

    public TestLibrary Library { get; }

    public ResourceFileLocalizer Localizer { get; }

    public InlineDispatcher Dispatcher { get; }

    public FakeImageFactory Images { get; }

    public RecordingAnnouncer Announcer { get; }

    public T Get<T>() where T : notnull => Library.Get<T>();

    public static Task<PresentationHost> CreateAsync(Action<IServiceCollection>? configure = null, string language = "en-US") =>
        CreateAsync(new TestDirectory(), configure, language);

    /// <summary>Opens the library in <paramref name="directory"/> (for example a copy of a synthetic benchmark catalog).</summary>
    public static async Task<PresentationHost> CreateAsync(TestDirectory directory, Action<IServiceCollection>? configure = null, string language = "en-US")
    {
        var localizer = new ResourceFileLocalizer(language);
        var dispatcher = new InlineDispatcher();
        var images = new FakeImageFactory();
        var announcer = new RecordingAnnouncer();
        var library = await TestLibrary.CreateAsync(directory, s =>
        {
            s.AddArchiveXStorage().AddArchiveXIndexing().AddArchiveXPreview().AddArchiveXDiagnostics();
            s.AddSingleton<ILocalizer>(localizer);
            s.AddSingleton<IUiDispatcher>(dispatcher);
            s.AddSingleton<IImageFactory>(images);
            s.AddSingleton<IAnnouncer>(announcer);
            s.AddSingleton(new ArchiveX.Application.Diagnostics.ApplicationInfo("0.0.0-test"));
            s.AddArchiveXPresentation();
            configure?.Invoke(s);
        });
        return new PresentationHost(library, localizer, dispatcher, images, announcer);
    }

    public void Dispose() => Library.Dispose();
}

public static class ServiceCollectionTestExtensions
{
    /// <summary>Replaces the registration of <typeparamref name="T"/> with <paramref name="wrap"/> around the original.</summary>
    public static IServiceCollection Decorate<T>(this IServiceCollection services, Func<T, IServiceProvider, T> wrap) where T : class
    {
        var original = services.Last(d => d.ServiceType == typeof(T));
        services.Remove(original);
        services.Add(ServiceDescriptor.Describe(typeof(T), sp =>
        {
            var inner = (T)(original.ImplementationInstance
                ?? original.ImplementationFactory?.Invoke(sp)
                ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!));
            return wrap(inner, sp);
        }, original.Lifetime));
        return services;
    }

    /// <summary>Makes calls to the named methods of <typeparamref name="T"/> fail with the exception <paramref name="fault"/> creates.</summary>
    public static IServiceCollection Fail<T>(this IServiceCollection services, Func<MethodInfo, Exception?> fault) where T : class =>
        services.Decorate<T>((inner, _) => FaultProxy.Wrap(inner, fault));
}

/// <summary>
/// Forwards every call to the real service unless <c>fault</c> returns an exception for the method; then a Task-returning
/// method returns a faulted task (as an awaited database call would) and any other method throws.
/// </summary>
public class FaultProxy<T> : DispatchProxy where T : class
{
    private T _inner = null!;
    private Func<MethodInfo, Exception?> _fault = null!;

    internal void Init(T inner, Func<MethodInfo, Exception?> fault)
    {
        _inner = inner;
        _fault = fault;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (_fault(targetMethod) is { } ex)
        {
            var returns = targetMethod.ReturnType;
            if (returns == typeof(Task))
            {
                return Task.FromException(ex);
            }

            if (returns.IsGenericType && returns.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var fromException = typeof(Task).GetMethods().Single(m => m.Name == nameof(Task.FromException) && m.IsGenericMethod);
                return fromException.MakeGenericMethod(returns.GetGenericArguments()[0]).Invoke(null, [ex]);
            }

            throw ex;
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(tie.InnerException);
            throw;
        }
    }
}

public static class FaultProxy
{
    public static T Wrap<T>(T inner, Func<MethodInfo, Exception?> fault) where T : class
    {
        var proxy = DispatchProxy.Create<T, FaultProxy<T>>();
        ((FaultProxy<T>)(object)proxy).Init(inner, fault);
        return proxy;
    }
}

/// <summary>Exceptions as the real layers raise them.</summary>
public static class Faults
{
    /// <summary>What <c>SqliteExecutor.WriteAsync</c> throws on SQLITE_FULL since Phase 10 (an IOException, audit AUD-006).</summary>
    public static Exception DiskFull() => new ArchiveX.Application.Persistence.DatabaseFullException("database or disk is full");

    public static Exception AccessDenied() => new UnauthorizedAccessException("Access to the path 'C:/secret/x' is denied.");

    public static Exception FileGone() => new FileNotFoundException("Could not find file 'C:/gone.jpg'.", "C:/gone.jpg");
}

/// <summary>Calls <c>intercept(method, args, callInner)</c> for every call; return <c>callInner()</c> to keep the real behaviour.</summary>
public class InterceptProxy<T> : DispatchProxy where T : class
{
    private T _inner = null!;
    private Func<MethodInfo, object?[]?, Func<object?>, object?> _intercept = null!;

    internal void Init(T inner, Func<MethodInfo, object?[]?, Func<object?>, object?> intercept)
    {
        _inner = inner;
        _intercept = intercept;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        return _intercept(targetMethod, args, () =>
        {
            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                ExceptionDispatchInfo.Throw(tie.InnerException);
                throw;
            }
        });
    }
}

public static class InterceptProxy
{
    public static T Wrap<T>(T inner, Func<MethodInfo, object?[]?, Func<object?>, object?> intercept) where T : class
    {
        var proxy = DispatchProxy.Create<T, InterceptProxy<T>>();
        ((InterceptProxy<T>)(object)proxy).Init(inner, intercept);
        return proxy;
    }

    public static IServiceCollection Intercept<T>(this IServiceCollection services, Func<MethodInfo, object?[]?, Func<object?>, object?> intercept) where T : class =>
        services.Decorate<T>((inner, _) => Wrap(inner, intercept));
}
