using DataPieMaui.Components.Pages;
using Microsoft.AspNetCore.Components;

namespace DataPieMaui.Components.Shared;

/// <summary>The content of a dialog that shows a form. Completing with true accepts it.</summary>
public abstract class DialogFormView<TForm> : LocalizedComponent
{
    [Parameter, EditorRequired] public TForm Form { get; set; } = default!;
    [Parameter] public EventCallback<bool> OnComplete { get; set; }
}
