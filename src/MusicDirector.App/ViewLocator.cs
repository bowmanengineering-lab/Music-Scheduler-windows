using Avalonia.Controls;
using Avalonia.Controls.Templates;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App;

/// <summary>Maps XxxViewModel to Views.XxxView by name.</summary>
public sealed class ViewLocator : IDataTemplate
{
    public Control? Build(object? data)
    {
        if (data is null) return null;
        var name = data.GetType().FullName!.Replace("ViewModels", "Views").Replace("ViewModel", "View");
        var type = Type.GetType(name);
        if (type is not null) return (Control)Activator.CreateInstance(type)!;
        return new TextBlock { Text = "Not Found: " + name };
    }

    public bool Match(object? data) => data is ViewModelBase;
}
