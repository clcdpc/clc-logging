using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Clc.Logging;

// Only the private native factory subscribes. There are no application callbacks here.
internal sealed class LocalFilterOptions : IOptionsMonitor<LoggerFilterOptions>
{
    private Action<LoggerFilterOptions, string?>? _refresh;
    public LoggerFilterOptions CurrentValue { get; private set; } = new();
    public LoggerFilterOptions Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<LoggerFilterOptions, string?> listener)
    {
        _refresh = listener;
        return null;
    }

    public void Update(LoggerFilterOptions filters)
    {
        _refresh?.Invoke(filters, Options.DefaultName);
        CurrentValue = filters;
    }
}
