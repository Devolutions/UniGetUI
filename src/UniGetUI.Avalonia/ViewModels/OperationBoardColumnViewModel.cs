using System.Collections.ObjectModel;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.PackageOperations;

namespace UniGetUI.Avalonia.ViewModels;

public sealed class OperationBoardColumnViewModel : ViewModelBase
{
    public OperationBoardColumnViewModel(OperationBoardColumn column, string title)
    {
        Column = column;
        Title = title;
    }

    public OperationBoardColumn Column { get; }

    public string Title { get; }

    public ObservableCollection<OperationViewModel> Operations { get; } = [];

    public string CountText => Operations.Count.ToString();

    public void NotifyCount() => OnPropertyChanged(nameof(CountText));
}
