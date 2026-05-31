using Microsoft.Maui.Controls;

namespace ChatApp.Client;

// Shared interaction polish: Discord-style hover highlights and tactile press
// animations for controls that are built in code (channel list, server icons,
// member rows, etc.) where XAML VisualState markup isn't convenient.
public static class UiEffects
{
    // Attach a CommonStates visual-state group so the element lightens on pointer
    // hover and returns to its base colour when the pointer leaves.
    public static void Hover(VisualElement element, Color normal, Color hover)
    {
        var group = new VisualStateGroup { Name = "CommonStates" };

        var normalState = new VisualState { Name = "Normal" };
        normalState.Setters.Add(new Setter
        {
            Property = VisualElement.BackgroundColorProperty,
            Value = normal
        });

        var over = new VisualState { Name = "PointerOver" };
        over.Setters.Add(new Setter
        {
            Property = VisualElement.BackgroundColorProperty,
            Value = hover
        });

        group.States.Add(normalState);
        group.States.Add(over);

        VisualStateManager.SetVisualStateGroups(element, new VisualStateGroupList { group });
    }

    // Quick scale "pop" so taps feel tactile.
    public static async Task PressAsync(VisualElement v)
    {
        await v.ScaleTo(0.94, 60, Easing.CubicOut);
        await v.ScaleTo(1.0, 90, Easing.SpringOut);
    }

    // Fade + slight rise as an element enters, for page/panel transitions.
    public static async Task FadeInAsync(VisualElement v, uint length = 220)
    {
        v.Opacity = 0;
        v.TranslationY = 8;
        await Task.WhenAll(
            v.FadeTo(1, length, Easing.CubicOut),
            v.TranslateTo(0, 0, length, Easing.CubicOut));
    }
}
