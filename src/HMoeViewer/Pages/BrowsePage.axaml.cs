using Avalonia.Controls;
using Avalonia.Input;

namespace HMoeViewer.Pages;

public partial class BrowsePage : ContentPage
{
    public BrowsePage()
    {
        InitializeComponent();
        Cards.PostScroll.GettingFocus += ResultsGettingFocus;
        Downloads.DownloadScroll.GettingFocus += ResultsGettingFocus;
    }

    private void SearchTextChanging(object? sender, TextChangingEventArgs e)
    {
        Cards.PostScroll.ScrollToHome();
        Downloads.DownloadScroll.ScrollToHome();
    }

    private static void ResultsGettingFocus(object? sender, FocusChangingEventArgs e)
    {
        // Reactivating the window restores focus to a card that may have scrolled off screen.
        if (sender is ScrollViewer viewer)
            viewer.BringIntoViewOnFocusChange = e.NavigationMethod switch
            {
                NavigationMethod.Pointer => false,
                NavigationMethod.Unspecified => e.OldFocusedElement is not null,
                _ => true
            };
    }
}
