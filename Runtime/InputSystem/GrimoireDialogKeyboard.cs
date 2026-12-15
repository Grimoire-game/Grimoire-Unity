using UnityEngine;
using UnityEngine.InputSystem;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace Grimoire.PluginV2
{
    internal static class GrimoireDialogKeyboard
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register() => GrimoireDialogView.ReadKeyboardSubmit = SubmitPressed;

        private static bool SubmitPressed()
        {
            var keyboard = Keyboard.current;
            return keyboard != null && (keyboard.spaceKey.wasPressedThisFrame ||
                keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame);
        }
    }
}
