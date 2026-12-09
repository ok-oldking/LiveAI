using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml;
using LiveAI.Core.Localization;

namespace LiveAI.App.Infrastructure;

/// <summary>{l:Tr 'Send'} — a translated string that follows language changes.</summary>
public sealed class TrExtension(string key) : MarkupExtension
{
    public string Key { get; set; } = key;

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new ReflectionBinding(nameof(Localizer.Language))
        {
            Source = Localizer.Instance,
            Mode = BindingMode.OneWay,
            Converter = new TranslateConverter(Key),
        };

    private sealed class TranslateConverter(string key) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Localizer.T(key);
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
