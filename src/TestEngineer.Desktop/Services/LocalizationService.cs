using System.Windows;
using System.Windows.Markup;
using TestEngineer.Desktop.ViewModels;

namespace TestEngineer.Desktop.Services;

public static class LocalizationService
{
    public static void Apply(string? language)
    {
        var app = Application.Current;
        if (app is not null && !app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.Invoke(() => Apply(language));
            return;
        }

        Loc.Initialize(language);
        if (app is not null)
        {
            foreach (var source in Loc.Catalog.Keys)
                app.Resources[Loc.ResourceKey(source)] = Loc.T(source);
            foreach (Window window in app.Windows)
                window.Language = XmlLanguage.GetLanguage(Loc.Language);
        }
        LocalizedObservableObject.RefreshLanguage();
    }
}
