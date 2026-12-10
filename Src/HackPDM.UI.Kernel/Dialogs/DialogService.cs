using System.Threading.Tasks;

using HackPDM.Core.Primitives;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Dialogs;

namespace HackPDM.Dialogs;

/// <summary>Kernel modal message and confirmation prompt service (purely modal dialogs; dockable panels live in <see cref="IDockablePanelService"/>).</summary>
public sealed class DialogService : IDialogService
{
	public Task<DialogResult> ShowMessageAsync(
		string message,
		string? caption = null,
		MessageBoxButtons buttons = MessageBoxButtons.OK,
		MessageBoxIcon icon = MessageBoxIcon.Information )
		=> MessageBox.ShowAsync( message, caption, buttons, icon );

	public async Task<bool> ConfirmAsync( string message, string caption, MessageBoxIcon icon = MessageBoxIcon.Question )
		=> DialogRules.IsConfirmResultApproved(
			await ShowMessageAsync( message, caption, MessageBoxButtons.YesNoCancel, icon ) );

	public async Task<ConfirmWithOptionResult> ConfirmWithOptionAsync(
		string message,
		string caption,
		string optionLabel,
		bool defaultOptionChecked = false,
		MessageBoxIcon icon = MessageBoxIcon.Question )
	{
		(DialogResult result, bool optionChecked) = await MessageBox.ShowWithOptionAsync(
			message, caption, MessageBoxButtons.YesNoCancel, icon, optionLabel, defaultOptionChecked );
		bool confirmed = DialogRules.IsConfirmResultApproved( result );
		return new ConfirmWithOptionResult( confirmed, confirmed && optionChecked );
	}
}
