using CommunityToolkit.Mvvm.ComponentModel;
using Trevunix.Localization;
using Wpf.Ui.Controls;

namespace Trevunix.ViewModels;

/// <summary>
///     One entry in a page's left section list. The page shows the selected section's view model
///     through a DataTemplate, so each section is just its own view model.
/// </summary>
public abstract partial class PageSection(string key, SymbolRegular icon) : ObservableObject
{
    public string Title { get; } = Tr.Get($"Section.{key}");
    public string Description { get; } = Tr.Get($"Section.{key}.Description");
    public SymbolRegular Icon { get; } = icon;

    /// <summary>Short live value shown at the right of the list entry, such as "42%".</summary>
    [ObservableProperty]
    private string _badge = "";

    /// <summary>The section came on screen: load what it shows and start measuring.</summary>
    public virtual void OnShown() { }

    /// <summary>The section left the screen: stop measuring.</summary>
    public virtual void OnHidden() { }
}

/// <summary>
///     A page with a section list. Only the open section runs, and only while the page is on
///     screen; <see cref="MainViewModel" /> says when that is.
/// </summary>
public abstract partial class SectionPage : ObservableObject
{
    private bool _onScreen;

    [ObservableProperty]
    private PageSection? _selected;

    partial void OnSelectedChanged(PageSection? oldValue, PageSection? newValue)
    {
        if (!_onScreen)
            return;
        oldValue?.OnHidden();
        newValue?.OnShown();
    }

    public virtual void OnShown()
    {
        _onScreen = true;
        Selected?.OnShown();
    }

    public virtual void OnHidden()
    {
        _onScreen = false;
        Selected?.OnHidden();
    }
}
