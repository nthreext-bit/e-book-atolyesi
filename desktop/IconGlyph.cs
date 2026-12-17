using System.Windows;
using System.Windows.Controls;

namespace KitaplikEditoru;

public static class IconGlyph
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
        "Glyph",
        typeof(string),
        typeof(IconGlyph),
        new FrameworkPropertyMetadata(string.Empty, OnGlyphChanged));

    public static string GetGlyph(DependencyObject element) =>
        (string)element.GetValue(GlyphProperty);

    public static void SetGlyph(DependencyObject element, string value) =>
        element.SetValue(GlyphProperty, value);

    private static void OnGlyphChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not MenuItem menuItem)
        {
            return;
        }

        var glyph = args.NewValue as string;
        menuItem.Icon = string.IsNullOrEmpty(glyph)
            ? null
            : new ContentControl
            {
                Content = glyph,
                ContentTemplateSelector = new IconTemplateSelector(),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
    }
}

public sealed class IconTemplateSelector : DataTemplateSelector
{
    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
    {
        if (item is string glyph && container is FrameworkElement element)
        {
            return element.TryFindResource(glyph) as DataTemplate ??
                   element.TryFindResource("IconGlyph.TextTemplate") as DataTemplate;
        }

        return base.SelectTemplate(item, container);
    }
}
