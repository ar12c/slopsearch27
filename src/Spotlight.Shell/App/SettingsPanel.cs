using Spotlight.Core.Settings;
using Spotlight.Shell.Input;

namespace Spotlight.Shell.App;

/// <summary>
/// App-layer state + input handling for the in-app settings panel (spec §7 / Task 8).
///
/// <para>This holds the EDITABLE state the user manipulates while the settings panel is open:
/// two <see cref="TextInputField"/> buffers (Base URL + API key), the focused field, the list
/// of model ids (fetched from <c>/v1/models</c> or carried from saved settings) plus the current
/// selection, and a transient notice string for inline feedback (fetch failure / save error).</para>
///
/// <para><b>Architecture rule:</b> the Render layer must not depend on App. The overlay draws from
/// a Render-side snapshot struct (<see cref="Spotlight.Shell.Render.ForegroundOverlay.SettingsView"/>)
/// that the host builds from this panel each frame — never from this type directly.</para>
///
/// <para><b>Threading:</b> the message thread is the SINGLE mutator of this state (mirrors the
/// <see cref="SpotlightViewModel"/> contract). All input methods + <see cref="SetModels"/> are
/// called on that thread; the background model fetch marshals its result back through a queue in
/// the host, which calls <see cref="SetModels"/> on the message thread.</para>
/// </summary>
internal sealed class SettingsPanel
{
    /// <summary>The three editable areas of the panel. Tab cycles through them in this order.</summary>
    public enum Field { BaseUrl, ApiKey, Model }

    private readonly TextInputField _baseUrl = new();
    private readonly TextInputField _apiKey = new();

    /// <summary>Base URL editable buffer (e.g. "https://api.openai.com/v1").</summary>
    public TextInputField BaseUrlField => _baseUrl;

    /// <summary>API key editable buffer. The real key lives here; the overlay only ever sees dots.</summary>
    public TextInputField ApiKeyField => _apiKey;

    /// <summary>The currently focused field (BaseUrl / ApiKey / Model).</summary>
    public Field Focused { get; private set; } = Field.BaseUrl;

    /// <summary>Model ids the user can pick from (from the endpoint or carried from saved settings).</summary>
    public List<string> Models { get; } = new();

    /// <summary>Index into <see cref="Models"/> of the selected model (clamped to a valid index, or 0).</summary>
    public int SelectedModel { get; private set; }

    /// <summary>Transient inline message (fetch failure, save validation error). Null = nothing to show.</summary>
    public string? Notice { get; private set; }

    /// <summary>
    /// Populates the editable state from <paramref name="model"/> (called on open). The two text
    /// fields are reset via Clear()+InsertText so caret/selection start clean; the model list is
    /// seeded from the saved <see cref="SettingsModel.Models"/> and the selection points at the saved
    /// <see cref="SettingsModel.Model"/> (or 0). Focus starts on Base URL; the notice is cleared.
    /// </summary>
    public void LoadFrom(SettingsModel model)
    {
        _baseUrl.Clear();
        _baseUrl.InsertText(model.BaseUrl ?? string.Empty);

        _apiKey.Clear();
        _apiKey.InsertText(model.ApiKey ?? string.Empty);

        Models.Clear();
        if (model.Models is { Length: > 0 })
            Models.AddRange(model.Models);
        // Ensure the saved model is selectable even if it isn't in the cached list yet.
        if (!string.IsNullOrWhiteSpace(model.Model) && !Models.Contains(model.Model))
            Models.Insert(0, model.Model);

        int idx = string.IsNullOrWhiteSpace(model.Model) ? -1 : Models.IndexOf(model.Model);
        SelectedModel = idx >= 0 ? idx : 0;

        Focused = Field.BaseUrl;
        Notice = null;
    }

    /// <summary>
    /// Builds a <see cref="SettingsModel"/> from the current editable state, carrying Hotkey + the
    /// model list over from <paramref name="baseline"/>. The chosen Model is <c>Models[SelectedModel]</c>
    /// when that index is valid, otherwise the baseline's Model (so a never-fetched list still saves a
    /// sensible value). This is the value validated + persisted on save.
    /// </summary>
    public SettingsModel ToModel(SettingsModel baseline)
    {
        string model = (SelectedModel >= 0 && SelectedModel < Models.Count)
            ? Models[SelectedModel]
            : baseline.Model;

        return new SettingsModel
        {
            BaseUrl = _baseUrl.Text,
            ApiKey = _apiKey.Text,
            Model = model,
            Hotkey = baseline.Hotkey,
            // Carry the full id list so a save preserves the cached model menu.
            Models = Models.Count > 0 ? Models.ToArray() : baseline.Models,
        };
    }

    // ---- Input (message thread) ------------------------------------------------

    /// <summary>Inserts a typed character into the focused text field. No-op when Model is focused
    /// (the model list isn't text-editable) or for control characters (caller pre-filters).</summary>
    public void InsertChar(char ch)
    {
        TextInputField? f = ActiveTextField();
        f?.InsertText(ch.ToString());
    }

    /// <summary>
    /// Routes a (non-character) key to the panel. Returns true when the key was handled here so the
    /// host can stop further processing. Enter/Esc are owned by the host (save/cancel) and are NOT
    /// handled here.
    /// </summary>
    /// <param name="vk">Win32 virtual-key code.</param>
    /// <param name="ctrl">True when Ctrl is held (for Ctrl+A/C/V on the text fields).</param>
    /// <param name="shift">True when Shift is held (extends the selection on arrow/Home/End).</param>
    public bool HandleKey(int vk, bool ctrl, bool shift)
    {
        // Tab cycles focus regardless of which field is active.
        if (vk == Interop.Win32.VK_TAB)
        {
            CycleFocus();
            return true;
        }

        // Up/Down move the model selection (active from any field so the user can adjust it without
        // tabbing into the list; the field stays focused for typing).
        if (vk == Interop.Win32.VK_UP)   { MoveSelection(-1); return true; }
        if (vk == Interop.Win32.VK_DOWN) { MoveSelection(+1); return true; }

        TextInputField? f = ActiveTextField();
        if (f is null)
            return false; // Model focused — nothing text-editable to route to.

        if (ctrl)
        {
            if (vk == Interop.Win32.VK_A) { f.SelectAll();     return true; }
            if (vk == Interop.Win32.VK_C) { f.CopySelection(); return true; }
            if (vk == Interop.Win32.VK_V) { f.Paste();         return true; }
            return false;
        }

        if (vk == Interop.Win32.VK_BACK)   { f.Backspace();        return true; }
        if (vk == Interop.Win32.VK_DELETE) { f.Delete();           return true; }
        if (vk == Interop.Win32.VK_LEFT)   { f.MoveLeft(shift);    return true; }
        if (vk == Interop.Win32.VK_RIGHT)  { f.MoveRight(shift);   return true; }
        if (vk == Interop.Win32.VK_HOME)   { f.MoveHome(shift);    return true; }
        if (vk == Interop.Win32.VK_END)    { f.MoveEnd(shift);     return true; }
        return false;
    }

    /// <summary>
    /// Places the caret at <paramref name="index"/> in <paramref name="field"/> and focuses it
    /// (mouse press / drag). With <paramref name="extend"/> the anchor is kept so the selection
    /// grows. No-op for the (non-text) Model field.
    /// </summary>
    public void SetCaret(Field field, int index, bool extend)
    {
        if (field == Field.Model) return;
        Focused = field;
        (field == Field.BaseUrl ? _baseUrl : _apiKey).SetCaret(index, extend);
    }

    /// <summary>Selects the word at <paramref name="index"/> in <paramref name="field"/> and focuses
    /// it (double-click). No-op for the Model field.</summary>
    public void SelectWordAt(Field field, int index)
    {
        if (field == Field.Model) return;
        Focused = field;
        (field == Field.BaseUrl ? _baseUrl : _apiKey).SelectWordAt(index);
    }

    /// <summary>Focus a specific field (used by click routing).</summary>
    public void FocusField(Field field) => Focused = field;

    /// <summary>Select the model at <paramref name="index"/> (used by click routing). Clamped/ignored
    /// when out of range. Also moves focus to the model list so subsequent Up/Down feel natural.</summary>
    public void SelectModelAt(int index)
    {
        if (index < 0 || index >= Models.Count)
            return;
        SelectedModel = index;
        Focused = Field.Model;
    }

    /// <summary>
    /// Replaces the model list (typically from the background <c>/v1/models</c> fetch) and sets the
    /// notice. Keeps the selection sensible: if the previously-selected id is still present it stays
    /// selected; otherwise selection resets to 0. Called on the message thread.
    /// </summary>
    public void SetModels(IReadOnlyList<string> ids, string? notice)
    {
        // Preserve the current selection by id where possible.
        string? prev = (SelectedModel >= 0 && SelectedModel < Models.Count) ? Models[SelectedModel] : null;

        Models.Clear();
        if (ids.Count > 0)
            Models.AddRange(ids);

        int idx = prev is null ? -1 : Models.IndexOf(prev);
        SelectedModel = idx >= 0 ? idx : 0;
        if (SelectedModel >= Models.Count)
            SelectedModel = Models.Count > 0 ? Models.Count - 1 : 0;

        Notice = notice;
    }

    /// <summary>
    /// Validates the current editable state for save-time feedback. Returns the validator errors
    /// (empty when valid) and sets <see cref="Notice"/> to the first error so the user sees why a
    /// save was rejected. <paramref name="baseline"/> supplies Hotkey/Model fallbacks.
    /// </summary>
    public IReadOnlyList<string> Validate(SettingsModel baseline)
    {
        IReadOnlyList<string> errors = SettingsValidator.Validate(ToModel(baseline));
        Notice = errors.Count > 0 ? errors[0] : null;
        return errors;
    }

    /// <summary>Sets the transient inline notice directly (e.g. a save IO failure from the host).</summary>
    public void SetNotice(string? notice) => Notice = notice;

    // ---- Helpers ---------------------------------------------------------------

    /// <summary>The text field backing the focused area, or null when the Model list is focused.</summary>
    private TextInputField? ActiveTextField() => Focused switch
    {
        Field.BaseUrl => _baseUrl,
        Field.ApiKey  => _apiKey,
        _             => null, // Field.Model — not text-editable
    };

    private void CycleFocus() => Focused = Focused switch
    {
        Field.BaseUrl => Field.ApiKey,
        Field.ApiKey  => Field.Model,
        _             => Field.BaseUrl,
    };

    private void MoveSelection(int delta)
    {
        if (Models.Count == 0)
            return;
        int next = SelectedModel + delta;
        if (next < 0) next = 0;
        if (next >= Models.Count) next = Models.Count - 1;
        SelectedModel = next;
    }
}
