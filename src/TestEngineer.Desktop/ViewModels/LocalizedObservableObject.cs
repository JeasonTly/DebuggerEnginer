using System.Collections.Concurrent;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TestEngineer.Desktop.ViewModels;

public abstract class LocalizedObservableObject : ObservableObject
{
    private static readonly List<WeakReference<LocalizedObservableObject>> Instances = [];
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> TextProperties = new();

    protected LocalizedObservableObject()
    {
        lock (Instances)
        {
            if (Instances.Count % 256 == 0)
                Instances.RemoveAll(reference => !reference.TryGetTarget(out _));
            Instances.Add(new(this));
        }
    }

    public static void RefreshLanguage()
    {
        LocalizedObservableObject[] targets;
        lock (Instances)
            targets = Instances.Select(reference => reference.TryGetTarget(out var target) ? target : null)
                .OfType<LocalizedObservableObject>().ToArray();
        foreach (var target in targets) target.OnLanguageChanged();
    }

    protected virtual void OnLanguageChanged()
    {
        foreach (var property in TextProperties.GetOrAdd(GetType(), type => type.GetProperties()
                     .Where(property => property.PropertyType == typeof(string) && property.CanRead && property.CanWrite
                         && property.GetIndexParameters().Length == 0).ToArray()))
        {
            if (property.GetValue(this) is not string value) continue;
            var translated = Loc.Refresh(value);
            if (translated != value) property.SetValue(this, translated);
        }
        OnPropertyChanged(string.Empty);
    }
}
