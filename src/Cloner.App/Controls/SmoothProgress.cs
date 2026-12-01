using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;

namespace Cloner.App.Controls;

/// <summary>
/// Valor de una barra de progreso que avanza con una animación corta en lugar de a saltos:
/// <c>controls:SmoothProgress.Value="{Binding Percent}"</c> en vez de <c>Value</c>.
/// </summary>
public static class SmoothProgress
{
    private static readonly Duration Step = new(TimeSpan.FromMilliseconds(450));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.RegisterAttached(
        "Value", typeof(double), typeof(SmoothProgress), new PropertyMetadata(0.0, OnValueChanged));

    public static double GetValue(DependencyObject element) => (double)element.GetValue(ValueProperty);

    public static void SetValue(DependencyObject element, double value) => element.SetValue(ValueProperty, value);

    private static void OnValueChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not RangeBase bar)
        {
            return;
        }

        var target = (double)e.NewValue;

        // Hacia atrás (un clonado nuevo vuelve a cero) no se anima: se coloca directamente.
        if (target < bar.Value)
        {
            bar.BeginAnimation(RangeBase.ValueProperty, null);
            bar.Value = target;
            return;
        }

        var animation = new DoubleAnimation(target, Step) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        bar.BeginAnimation(RangeBase.ValueProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }
}
