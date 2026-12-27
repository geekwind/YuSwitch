using System.Text.Json;
using AntDesign.JsInterop;
using Microsoft.JSInterop;

namespace YuSwitch.Components;

/// <summary>Shares DOM listeners within one interactive server circuit.</summary>
internal sealed class ServerDomEventService : DomEventService
{
    private readonly IJSRuntime _js;
    public ServerDomEventService(IJSRuntime js) : base(js) => _js = js;

    private readonly DomEventSubscriptionStore _store = new();

    public override IDomEventListener CreateDomEventListerner() => new ServerListener(_js, _store);

    private sealed class ServerListener(IJSRuntime runtime, DomEventSubscriptionStore store)
        : DomEventListener(runtime, store)
    {
        public override void AddShared<T>(object dom, string eventName, Action<T> callback, bool preventDefault = false)
        {
            // Ant Design 1.6.2 queues the table/textarea unload hint with setTimeout.
            // Firefox has closed the SignalR socket by the time that callback runs.
            // Server components already dispose on circuit shutdown. Keep ordinary
            // DOM events and cancellable navigation prompts intact.
            if (dom is "window" && eventName == "beforeunload" && !preventDefault &&
                typeof(T) == typeof(JsonElement) && callback.Target?.GetType().Assembly == typeof(AntDesign.TextArea).Assembly)
                return;
            base.AddShared(dom, eventName, callback, preventDefault);
        }
    }
}
