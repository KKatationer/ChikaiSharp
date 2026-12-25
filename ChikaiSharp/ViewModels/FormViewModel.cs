using ChikaiSharp.Services;

namespace ChikaiSharp.ViewModels;

internal sealed class FormViewModel : ObservableObject
{
    public RelayCommand AcceptCommand
    {
        get;
    }
    internal Func<string?>? Validate
    {
        get; set;
    }

    public string Error
    {
        get;
        private set => SetProperty(ref field, value);
    } = "";

    public bool CanAccept
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
                AcceptCommand.NotifyCanExecuteChanged();
        }
    } = true;

    internal FormViewModel(Action accepted)
    {
        AcceptCommand = new RelayCommand(() =>
        {
            var problem = Validate?.Invoke();
            Error = problem ?? "";
            if (problem == null)
                accepted();
        }, () => CanAccept);
    }
}
