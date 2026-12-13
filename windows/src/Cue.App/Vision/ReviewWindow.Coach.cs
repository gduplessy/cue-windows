using System.Windows;
using Cue.Core.Vision;

namespace Cue.App.Vision;

internal partial class ReviewWindow
{
    private CancellationTokenSource? _turn;

    private void Suggest(bool ai)
    {
        if (_turn is not null) return;
        var moment = CoachMoment.At(_review, _position);
        if (moment is null)
        {
            Question.Text = "Choose a point just after a completed transcript segment.";
            return;
        }
        string label = At(moment.Ms) + "  ·  ";
        Question.Text = label + moment.LocalQuestion;
        if (!ai) return;
        Pause();
        var source = _review;
        var answer = MessageBox.Show(this,
            "Send this excerpt to your configured AI provider? Your CLI’s retention settings apply. No video or audio will be sent.\n\n" + moment.Excerpt,
            "Coach this moment", MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.OK && source == _review && !_closed) _ = AskAsync(moment, label);
    }

    private async Task AskAsync(CoachMoment moment, string label)
    {
        using var turn = new CancellationTokenSource();
        _turn = turn;
        Ask.IsEnabled = false;
        Question.Text = label + "Asking Cue…";
        try
        {
            var result = await _call.VisualQuestionAsync(moment, turn.Token);
            if (!turn.IsCancellationRequested) Question.Text = label + result;
        }
        catch (OperationCanceledException) when (turn.IsCancellationRequested) { }
#pragma warning disable CA1031 // A failed optional provider must leave the local suggestion usable.
        catch (Exception)
#pragma warning restore CA1031
        {
            if (!turn.IsCancellationRequested) Question.Text = label + "AI unavailable. " + moment.LocalQuestion;
        }
        finally
        {
            _turn = null;
            Ask.IsEnabled = true;
        }
    }

    private void LocalCoach(object sender, RoutedEventArgs e) => Suggest(false);
    private void AskCoach(object sender, RoutedEventArgs e) => Suggest(true);
}
