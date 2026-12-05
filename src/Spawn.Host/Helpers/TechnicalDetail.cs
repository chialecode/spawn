using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Spawn.Host.Services;

namespace Spawn.Host.Helpers;

/// <summary>
/// Attached markers that tie an element's visibility to the "显示技术细节" preference.
/// <para><c>helpers:TechnicalDetail.Only="True"</c> shows the element only while technical details are on.</para>
/// <para><c>helpers:TechnicalDetail.PlayerOnly="True"</c> shows it only while they are off (the plain-language twin).</para>
/// <para><c>helpers:TechnicalDetail.ToolTipOnly="True"</c> keeps the element visible but enables its tooltip only while
/// technical details are on (for tooltips that explain implementation details).</para>
/// The marker owns the element's <see cref="UIElement.Visibility"/>; when the element also needs its own
/// visibility condition, put the marker on a wrapping panel instead.
/// </summary>
public static class TechnicalDetail
{
    private static readonly BooleanToVisibilityConverter VisibilityConverter = new();

    public static readonly DependencyProperty OnlyProperty = DependencyProperty.RegisterAttached(
        "Only",
        typeof(bool),
        typeof(TechnicalDetail),
        new PropertyMetadata(false, (d, e) => Apply(d, (bool)e.NewValue, nameof(UiPreferences.ShowTechnicalDetails))));

    public static readonly DependencyProperty PlayerOnlyProperty = DependencyProperty.RegisterAttached(
        "PlayerOnly",
        typeof(bool),
        typeof(TechnicalDetail),
        new PropertyMetadata(false, (d, e) => Apply(d, (bool)e.NewValue, nameof(UiPreferences.HideTechnicalDetails))));

    public static readonly DependencyProperty ToolTipOnlyProperty = DependencyProperty.RegisterAttached(
        "ToolTipOnly",
        typeof(bool),
        typeof(TechnicalDetail),
        new PropertyMetadata(false, OnToolTipOnlyChanged));

    public static bool GetToolTipOnly(DependencyObject element) => (bool)element.GetValue(ToolTipOnlyProperty);

    public static void SetToolTipOnly(DependencyObject element, bool value) => element.SetValue(ToolTipOnlyProperty, value);

    public static bool GetOnly(DependencyObject element) => (bool)element.GetValue(OnlyProperty);

    public static void SetOnly(DependencyObject element, bool value) => element.SetValue(OnlyProperty, value);

    public static bool GetPlayerOnly(DependencyObject element) => (bool)element.GetValue(PlayerOnlyProperty);

    public static void SetPlayerOnly(DependencyObject element, bool value) => element.SetValue(PlayerOnlyProperty, value);

    private static void OnToolTipOnlyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue)
        {
            BindingOperations.SetBinding(d, ToolTipService.IsEnabledProperty, new Binding(nameof(UiPreferences.ShowTechnicalDetails))
            {
                Source = UiPreferences.Instance,
                Mode = BindingMode.OneWay,
            });
        }
        else
        {
            BindingOperations.ClearBinding(d, ToolTipService.IsEnabledProperty);
        }
    }

    private static void Apply(DependencyObject d, bool enabled, string preferencePath)
    {
        if (d is not UIElement element)
        {
            return;
        }

        if (enabled)
        {
            BindingOperations.SetBinding(element, UIElement.VisibilityProperty, new Binding(preferencePath)
            {
                Source = UiPreferences.Instance,
                Converter = VisibilityConverter,
                Mode = BindingMode.OneWay,
            });
        }
        else
        {
            BindingOperations.ClearBinding(element, UIElement.VisibilityProperty);
        }
    }
}
