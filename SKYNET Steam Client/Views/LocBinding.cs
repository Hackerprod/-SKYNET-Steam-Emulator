using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using SKYNET.Client.Services;

namespace SKYNET.Client.Views;

/// <summary>
/// The WPF side of <see cref="Loc"/>: a notifying indexer that XAML binds to, so every translated string follows the language live and no window is
/// rebuilt. <c>Text="{loc:T Options.Header}"</c> is a OneWay binding to <c>Loc.Instance["Options.Header"]</c>; a language change raises
/// "Item[]" once and WPF re-reads every bound string (Text, Content, ToolTip, Title, templates and styles included).
/// The event of <see cref="Loc"/> is raised while Loc holds its lock, on any thread, so the handler only queues the notification on the UI dispatcher.
/// </summary>
public sealed class LocSource : INotifyPropertyChanged
{
    public static LocSource Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    private LocSource() { Loc.LanguageChanged += OnLanguageChanged; }

    /// <summary>Text of a key in the current language (the binding path is <c>[key]</c>).</summary>
    public string this[string key] => Loc.T(key);

    /// <summary>"en" or "es"; a MultiBinding source that makes formatted texts re-evaluate on a switch.</summary>
    public string Language => Loc.Language;

    private static void OnLanguageChanged()
    {
        // Never block here: Loc holds its lock. Queue the notification; the handler reads the language that is current when it runs.
        var d = Application.Current?.Dispatcher;
        if (d == null || d.HasShutdownStarted) return;
        try { d.BeginInvoke(new Action(Instance.Raise)); } catch (Exception) { /* shutting down */ }
    }

    private void Raise()
    {
        var h = PropertyChanged;
        if (h == null) return;
        h(this, new PropertyChangedEventArgs("Item[]"));
        h(this, new PropertyChangedEventArgs(nameof(Language)));
    }
}

/// <summary><c>{loc:T Key}</c>: a plain translated string (OneWay binding to <see cref="LocSource"/>).</summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }
    public TExtension(string key) { Key = key; }

    [ConstructorArgument("key")]
    public string Key { get; set; } = "";

    public Binding ToBinding()
    {
        // The indexer path "[key]" cannot carry ']' '[' ',' '^' or other path syntax; such a key goes through a converter instead of throwing.
        if (Key.Length > 0 && Key.All(c => char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-'))
            return new Binding("[" + Key + "]") { Source = LocSource.Instance, Mode = BindingMode.OneWay };
        return new Binding(nameof(LocSource.Language)) { Source = LocSource.Instance, Mode = BindingMode.OneWay, Converter = LocKeyConverter.Instance, ConverterParameter = Key };
    }

    public override object ProvideValue(IServiceProvider serviceProvider) => ToBinding().ProvideValue(serviceProvider);
}

/// <summary>
/// <c>{loc:F Key, Path=Name, Path2=Count}</c>: a translated format string whose <c>{0}</c>, <c>{1}</c> come from bindings relative to the DataContext
/// (the replacement of <c>StringFormat</c>, which cannot take a translated format). Re-evaluated on a language change and on a change of any argument.
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class FExtension : MarkupExtension
{
    public FExtension() { }
    public FExtension(string key) { Key = key; }

    [ConstructorArgument("key")]
    public string Key { get; set; } = "";
    public string? Path { get; set; }
    public string? Path2 { get; set; }
    public string? Path3 { get; set; }

    public BindingBase ToBinding()
    {
        var mb = new MultiBinding { Converter = LocFormatConverter.Instance, ConverterParameter = Key, Mode = BindingMode.OneWay };
        mb.Bindings.Add(new Binding(nameof(LocSource.Language)) { Source = LocSource.Instance, Mode = BindingMode.OneWay });
        foreach (var path in new[] { Path, Path2, Path3 })
            if (path != null) mb.Bindings.Add(new Binding(path) { Mode = BindingMode.OneWay });
        return mb;
    }

    public override object ProvideValue(IServiceProvider serviceProvider) => ToBinding().ProvideValue(serviceProvider);
}

internal sealed class LocFormatConverter : IMultiValueConverter
{
    public static LocFormatConverter Instance { get; } = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var args = new object?[Math.Max(0, values.Length - 1)];
        for (var i = 1; i < values.Length; i++) args[i - 1] = values[i] == DependencyProperty.UnsetValue ? "" : values[i];
        return Loc.T((string)parameter, args);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

internal sealed class LocKeyConverter : IValueConverter
{
    public static LocKeyConverter Instance { get; } = new();
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Loc.T((string)parameter);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
