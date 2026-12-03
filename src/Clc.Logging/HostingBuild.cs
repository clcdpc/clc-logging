using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Clc.Logging;

// .NET 10 publishes a HostBuilding event with an IHostBuilder before Worker and Web build
// their service provider. Finalize after application callbacks for the default container.
internal sealed class HostingBuild : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    private static readonly IDisposable Subscription = DiagnosticListener.AllListeners.Subscribe(new HostingBuild());

    public static void Configure(IHostApplicationBuilder builder, Action<IServiceCollection> configure)
    {
        _ = Subscription;
        builder.Properties[typeof(HostingBuild)] = configure;
    }

    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name == "Microsoft.Extensions.Hosting") { listener.Subscribe(this, static name => name == "HostBuilding"); }
    }

    public void OnNext(KeyValuePair<string, object?> notification)
    {
        if (notification.Key == "HostBuilding" && notification.Value is IHostBuilder builder &&
            builder.Properties.Remove(typeof(HostingBuild), out var configure))
        {
            builder.ConfigureContainer<object>((_, container) =>
            {
                if (container is not IServiceCollection services)
                {
                    throw new NotSupportedException("Clc.Logging requires a host container built from an IServiceCollection.");
                }
                ((Action<IServiceCollection>)configure!)(services);
            });
        }
    }

    public void OnCompleted() { }
    public void OnError(Exception error) { }
}
