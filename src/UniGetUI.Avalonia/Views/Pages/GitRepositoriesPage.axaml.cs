using Avalonia;
using Avalonia.Controls;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels.Pages;

namespace UniGetUI.Avalonia.Views.Pages;

public partial class GitRepositoriesPage : UserControl
{
    private const int RepositoriesRow = 4;
    private const int DetailsRow = 6;

    public GitRepositoriesPage(GitRepositoriesViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;

        PageGrid.RowDefinitions[DetailsRow].Height = new GridLength(GitRepositoryList.DetailsHeight);
        DetailsSplitter.DragCompleted += (_, _) => SaveDetailsHeight();

        RepositoryList.PropertyChanged += (_, e) =>
        {
            if (e.Property == ListBox.ScrollProperty && RepositoryList.Scroll is ScrollViewer viewer)
                KeepHeaderAboveViewport(RepositoryHeaderBorder, viewer);
        };
        KeepHeaderAboveViewport(WorktreeHeaderBorder, WorktreeScroll);
    }

    private static void KeepHeaderAboveViewport(Border header, ScrollViewer viewer)
    {
        void Update() =>
            header.Margin = new Thickness(0, 0, Math.Max(0, viewer.Bounds.Width - viewer.Viewport.Width), 0);

        viewer.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ViewportProperty || e.Property == BoundsProperty)
                Update();
        };
        Update();
    }

    /// <summary>
    /// Keeps the height the panel was dragged to. The splitter can turn the clones' row into a fixed height
    /// too, so it is made to fill the rest again, and resizing the window grows or shrinks the clones instead.
    /// </summary>
    private void SaveDetailsHeight()
    {
        double height = PageGrid.RowDefinitions[DetailsRow].ActualHeight;
        if (height <= 0) return;
        PageGrid.RowDefinitions[RepositoriesRow].Height = new GridLength(1, GridUnitType.Star);
        PageGrid.RowDefinitions[DetailsRow].Height = new GridLength(height);
        GitRepositoryList.DetailsHeight = height;
    }
}
