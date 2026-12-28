using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Reepax.Models;

namespace Reepax.Helpers;

public sealed class PackageColorMarker : FrameworkElement
{
    public static readonly DependencyProperty MarkerColorProperty = DependencyProperty.Register(
        nameof(MarkerColor), typeof(PackageColor), typeof(PackageColorMarker),
        new PropertyMetadata(PackageColor.None, (owner, args) =>
        {
            var marker = (PackageColorMarker)owner;
            if (args.NewValue is PackageColor.None) marker.ClearValue(BrushProperty);
            else marker.SetResourceReference(BrushProperty, BrushKey((PackageColor)args.NewValue));
        }));

    private static readonly DependencyProperty BrushProperty = DependencyProperty.Register(
        "MarkerBrush", typeof(SolidColorBrush), typeof(PackageColorMarker),
        new PropertyMetadata(null, (owner, _) => ((PackageColorMarker)owner).UpdateColor()));

    private static readonly DependencyProperty DisplayColorProperty = DependencyProperty.Register(
        "DisplayColor", typeof(Color), typeof(PackageColorMarker),
        new FrameworkPropertyMetadata(default(Color), FrameworkPropertyMetadataOptions.AffectsRender));

    public PackageColor MarkerColor
    {
        get => (PackageColor)GetValue(MarkerColorProperty);
        set => SetValue(MarkerColorProperty, value);
    }

    internal static string BrushKey(PackageColor color) => $"PackageColor{color}Brush";
    internal Color DisplayColor => (Color)GetValue(DisplayColorProperty);
    private object? _renderedPackage;
    private ColorAnimation? _transition;

    public PackageColorMarker()
    {
        IsHitTestVisible = false;
        DataContextChanged += (_, _) => Reset();
        Unloaded += (_, _) => Reset();
        IsVisibleChanged += (_, _) => Reset();
    }

    private void Reset()
    {
        _renderedPackage = null;
        _transition = null;
        BeginAnimation(DisplayColorProperty, null);
    }

    private void UpdateColor()
    {
        _transition = null;
        var start = DisplayColor;
        var to = (GetValue(BrushProperty) as SolidColorBrush)?.Color ?? default;
        BeginAnimation(DisplayColorProperty, null);
        SetValue(DisplayColorProperty, to);
        // Never blend the previous package's color into a recycled row.
        if (!IsVisible || _renderedPackage == null || !ReferenceEquals(_renderedPackage, DataContext) ||
            !SystemParameters.ClientAreaAnimation || start == to) return;

        if (start.A == 0) start = to with { A = 0 };
        if (to.A == 0) to = start with { A = 0 };
        var animation = new ColorAnimation(start, to, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        _transition = animation;
        animation.Completed += (_, _) =>
        {
            if (_transition != animation) return;
            _transition = null;
            BeginAnimation(DisplayColorProperty, null);
        };
        BeginAnimation(DisplayColorProperty, animation);
    }

    protected override void OnRender(DrawingContext context)
    {
        _renderedPackage = DataContext;
        var color = DisplayColor;
        if (color.A == 0 || ActualHeight <= 6 || ActualWidth < 6) return;

        var tint = new LinearGradientBrush(color with { A = (byte)(color.A * 0.14) }, color with { A = 0 }, 0);
        context.DrawRectangle(tint, null, new Rect(0, 0, Math.Min(190, ActualWidth), ActualHeight));
        if (ColorHelper.NeedsSwatchEdge(color) && ActualHeight > 8)
        {
            var edge = new SolidColorBrush(Colors.Gray with { A = (byte)(color.A * 0.8) });
            context.DrawRoundedRectangle(edge, null, new Rect(1, 2, 5, ActualHeight - 4), 2.5, 2.5);
        }
        context.DrawRoundedRectangle(new SolidColorBrush(color), null, new Rect(2, 3, 3, ActualHeight - 6), 1.5, 1.5);
    }
}
