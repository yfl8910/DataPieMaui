using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.Logging;

#pragma warning disable BL0006 // Exercise actual rendered event handlers, rather than calling change handlers directly.
internal sealed class ComponentEventRenderer(IServiceProvider services, ILoggerFactory logger) : Renderer(services, logger)
{
    public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
    protected override void HandleException(Exception exception) => throw new InvalidOperationException("Component event failed", exception);
    protected override Task UpdateDisplayAsync(in RenderBatch batch) => Task.CompletedTask;
    public async Task<int> Mount(IComponent component, Dictionary<string, object?> parameters)
    {
        int id = AssignRootComponentId(component); await RenderRootComponentAsync(id, ParameterView.FromDictionary(parameters)); return id;
    }
    /// <summary>Creates the component with its injected services.</summary>
    public async Task<(int Id, T Component)> Mount<T>(Dictionary<string, object?> parameters) where T : IComponent
    {
        var component = (T)InstantiateComponent(typeof(T)); return (await Mount(component, parameters), component);
    }
    public bool HasElement(int id, string attributeName, string attributeValue)
    {
        var frames = GetCurrentRenderTreeFrames(id);
        return frames.Array.Take(frames.Count).Any(frame => frame.FrameType == RenderTreeFrameType.Attribute
            && frame.AttributeName == attributeName && frame.AttributeValue?.ToString() == attributeValue);
    }
    public Task Fire(int id, string attributeName, string attributeValue, string eventName, EventArgs args)
    {
        ulong handler = FindHandler(id, attributeName, attributeValue, eventName);
        if (handler != 0) return DispatchEventAsync(handler, null, args);
        throw new Exception("Missing event " + eventName + " for " + attributeValue);
    }

    private ulong FindHandler(int id, string attributeName, string attributeValue, string eventName)
    {
        var frames = GetCurrentRenderTreeFrames(id);
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames.Array[i].FrameType == RenderTreeFrameType.Component)
            {
                ulong childHandler = FindHandler(frames.Array[i].ComponentId, attributeName, attributeValue, eventName);
                if (childHandler != 0) return childHandler;
            }
            if (frames.Array[i].FrameType != RenderTreeFrameType.Element) continue;
            bool match = false; ulong handler = 0;
            for (int j = i + 1; j < frames.Count && frames.Array[j].FrameType == RenderTreeFrameType.Attribute; j++)
            {
                var attribute = frames.Array[j];
                if (attribute.AttributeName == attributeName && attribute.AttributeValue?.ToString() == attributeValue) match = true;
                if (attribute.AttributeName == eventName) handler = attribute.AttributeEventHandlerId;
            }
            if (match && handler != 0) return handler;
        }
        return 0;
    }
}
#pragma warning restore BL0006
