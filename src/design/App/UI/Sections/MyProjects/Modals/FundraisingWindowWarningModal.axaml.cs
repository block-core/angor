using Avalonia.Controls;
using App.UI.Shared.Helpers;
using App.UI.Shell;

namespace App.UI.Sections.MyProjects.Modals;

/// <summary>
/// Confirm/cancel warning shown when a user sets the fundraising window
/// ("Fundraising Close") to more than 3 months — commonly mistaken for the
/// project's overall duration, which is actually set later via Stages.
/// The modal owns dismissal for its own buttons; for backdrop click / Android back
/// the shell hides the modal itself after <see cref="OnBackdropCloseRequested"/>,
/// so the callbacks must not call HideModal (avoids a double hide).
/// </summary>
public partial class FundraisingWindowWarningModal : UserControl, IBackdropCloseable
{
    private readonly Action? _onConfirm;
    private readonly Action? _onCancel;

    /// <summary>Parameterless ctor for XAML designer.</summary>
    public FundraisingWindowWarningModal() : this("3 months", null, null) { }

    public FundraisingWindowWarningModal(string durationText, Action? onConfirm, Action? onCancel)
    {
        _onConfirm = onConfirm;
        _onCancel = onCancel;
        InitializeComponent();

        var questionText = this.FindControl<TextBlock>("QuestionText");
        if (questionText != null)
            questionText.Text = $"Are you sure you want to fundraise for {durationText}?";

        var yesButton = this.FindControl<Button>("YesButton");
        if (yesButton != null) yesButton.Click += (_, _) => Confirm();

        var noButton = this.FindControl<Button>("NoButton");
        if (noButton != null) noButton.Click += (_, _) => Cancel();

        var closeButton = this.FindControl<Button>("CloseButton");
        if (closeButton != null) closeButton.Click += (_, _) => Cancel();
    }

    private void Confirm()
    {
        _onConfirm?.Invoke();
        ShellService.HideModal();
    }

    private void Cancel()
    {
        _onCancel?.Invoke();
        ShellService.HideModal();
    }

    /// <summary>
    /// Backdrop click / Android back is treated the same as "No" — the safer default.
    /// The shell hides the modal after this returns; don't hide it here.
    /// </summary>
    public void OnBackdropCloseRequested() => _onCancel?.Invoke();
}
