using System.Text.Json;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private void WirePresetOrganization(PresetGallery gallery, Action<string> showStatus)
    {
        gallery.OrganizationRequested += entry =>
        {
            if (closing || busy)
                return;
            try
            {
                var items = characterLibrary.ReadPresetOrganization();
                using var dialog = new PresetOrganizationDialog(entry.Name,
                    items.GetValueOrDefault(entry.Id, PresetOrganization.Empty), items.Values.Select(item => item.Category));
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    Save(entry, _ => dialog.Value);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                showStatus($"无法读取预设分类。{error.Message}");
            }
        };
        gallery.FavoriteRequested += entry => Save(entry, item => item with { Favorite = !item.Favorite });

        void Save(LibraryCharacter entry, Func<PresetOrganization, PresetOrganization> update)
        {
            if (busy || closing)
                return;
            try
            {
                ShowPresetOrganization(characterLibrary.UpdatePresetOrganization(entry.Id, update));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                showStatus($"无法保存预设分类。{error.Message}");
            }
        }
    }

    private void LoadPresetOrganization(Action<string> showStatus)
    {
        try { ShowPresetOrganization(characterLibrary.ReadPresetOrganization()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            showStatus($"无法读取预设分类。{error.Message}");
        }
    }

    private void ShowPresetOrganization(IReadOnlyDictionary<Guid, PresetOrganization> organization)
    {
        characterPresetPanel.SetOrganization(organization);
        fusionPanel.PresetBoard.SetOrganization(organization);
    }
}
