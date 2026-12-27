using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace Flick.App.Controls;

/// <summary>A Grid whose cursor can change, for the timeline's trim handles.</summary>
public sealed partial class LaneSurface : Grid
{
    private InputSystemCursorShape _shape = InputSystemCursorShape.Arrow;

    public void ShowCursor(InputSystemCursorShape shape)
    {
        if (_shape == shape) return;
        _shape = shape;
        ProtectedCursor = InputSystemCursor.Create(shape);
    }
}
