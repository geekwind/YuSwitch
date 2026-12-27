using Microsoft.AspNetCore.Components.Server.Circuits;

namespace YuSwitch.Services;

/// <summary>
/// Blazor keeps a disconnected circuit for reconnection. Detach live feeds
/// immediately so a closed tab cannot queue JS calls and hold log batches
/// until the interop timeout. Circuit events and components run on its dispatcher.
/// </summary>
public sealed class RealtimeCircuit(RealtimeNotificationService notifications) : CircuitHandler
{
    private readonly Dictionary<(string Id, string Topic), Action<NotificationContext?>> _feeds = new();
    public bool Connected { get; private set; }

    public void Subscribe(string id, string topic, Action<NotificationContext?> callback)
    {
        _feeds[(id, topic)] = callback;
        if (Connected) notifications.Subscribe(id, topic, callback);
    }

    public void Unsubscribe(string id, string topic)
    {
        _feeds.Remove((id, topic));
        notifications.Unsubscribe(id, topic);
    }

    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        Connected = false;
        foreach (var (id, topic) in _feeds.Keys)
            notifications.Unsubscribe(id, topic);
        return Task.CompletedTask;
    }

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        Connected = true;
        foreach (var ((id, topic), callback) in _feeds.ToArray())
        {
            notifications.Subscribe(id, topic, callback);
            // Recover the gap from SQLite, including the last batch before disconnect.
            callback(new NotificationContext { RequiresReload = true });
        }
        return Task.CompletedTask;
    }
}
