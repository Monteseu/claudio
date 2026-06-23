using System;
using UnityEngine;

namespace Claudio.UI
{
    /// <summary>
    /// Common surface for the settings UI so AgentManager can use either the legacy uGUI panel
    /// (<see cref="SettingsPanel"/>) or the UI Toolkit one (<see cref="SettingsPanelUITK"/>)
    /// interchangeably — flip one flag to switch.
    /// </summary>
    public interface ISettingsPanel
    {
        bool IsOpen { get; }
        Action<SettingsData> OnSave { get; set; }
        Action<float, float> OnPreview { get; set; }   // live (textScale, petScale)
        Action OnPickFile { get; set; }                 // request an async file pick
        Action<string> OnAuthorizeGcal { get; set; }    // run Google Calendar OAuth with the given creds path
        Action<string> OnRefreshOllamaModels { get; set; } // fetch installed models for the given endpoint

        void Build(Transform canvas, Font font);
        void Open(SettingsData d);
        void Close();
        void SetPickedFile(string path);
        void SetOllamaModels(string[] models, string error); // populate the model dropdown (async result)
    }
}
