using System.Text;
using ReplioDesktop.Models;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// The «Подсказки» tab of a meeting (UX audit 2026-11-27, №17): what Replio suggested during the call, with the question
/// that asked for it. Before, this history lived only in the hidden service tab, so after a call it could not be found.
/// </summary>
public partial class MainViewModel
{
    public bool HasSessionHints => SelectedSession?.AssistDialog.Count > 0;

    public string SessionHintsText
    {
        get
        {
            SessionSummary? session = SelectedSession;
            if (session == null || session.AssistDialog.Count == 0)
            {
                return L["SessionHintsEmpty"];
            }

            var text = new StringBuilder();
            foreach (SessionAssistMessage message in session.AssistDialog)
            {
                bool user = message.Role == "User";
                if (user && text.Length > 0)
                {
                    text.AppendLine();
                }

                text.Append(message.Timestamp.ToString("HH:mm"))
                    .Append(" · ")
                    .Append(user ? L["OverlayRoleUser"] : L["OverlayRoleAssistant"])
                    .Append(": ")
                    .AppendLine(message.Text);
            }

            return text.ToString().TrimEnd();
        }
    }

    private void OnSessionHintsChanged()
    {
        OnPropertyChanged(nameof(HasSessionHints));
        OnPropertyChanged(nameof(SessionHintsText));
    }
}
