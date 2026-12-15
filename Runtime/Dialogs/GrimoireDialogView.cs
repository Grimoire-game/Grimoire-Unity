using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Grimoire.PluginV2
{
    /// <summary>
    /// Default dialog box: speaker name, line text, a Continue button, and one
    /// button per answer. Works with Unity UI Text and TextMesh Pro.
    ///
    /// It only uses the public GrimoireDialogPlayer API (OnLine, OnChoices,
    /// OnDialogEnded, Next, Choose), so you can copy it as a starting point for
    /// your own UI.
    /// </summary>
    [AddComponentMenu("Grimoire/Grimoire Dialog View")]
    public class GrimoireDialogView : MonoBehaviour
    {
        [Tooltip("The player to display. Found in parents when left empty.")]
        public GrimoireDialogPlayer player;

        [Tooltip("Shown while a dialog plays, hidden otherwise. Use a child object, not this one.")]
        public GameObject panel;

        [Tooltip("Text or TextMesh Pro object for the speaker name.")]
        public GameObject speakerText;

        [Tooltip("Text or TextMesh Pro object for the line.")]
        public GameObject bodyText;

        public Button continueButton;

        [Tooltip("Parent for the answer buttons.")]
        public Transform choiceContainer;

        [Tooltip("Copied once per answer. Keep it inactive.")]
        public Button choiceButtonTemplate;

        [Tooltip("Hide the panel when no dialog is playing.")]
        public bool hideWhenIdle = true;

        public string continueLabel = "Continue";
        public string closeLabel = "Close";

        private readonly List<Button> _choiceButtons = new List<Button>();
        private GrimoireDialogPlayer _subscribed;
        private DialogLine _shownLine;
        private GameObject _previousSelection;
        private Button _focus;
        private int _shownFrame;

        internal static System.Func<bool> ReadKeyboardSubmit;

        private void Awake()
        {
            if (player == null)
            {
                player = GetComponentInParent<GrimoireDialogPlayer>();
            }

            if (choiceButtonTemplate != null)
            {
                choiceButtonTemplate.gameObject.SetActive(false);
            }
        }

        private void OnEnable()
        {
            Subscribe();

            if (player != null && player.IsPlaying && player.CurrentLine != null)
            {
                Show(player.CurrentLine);
            }
            else
            {
                Hide();
            }
        }

        private void OnDisable()
        {
            ReleaseFocus();
            Unsubscribe();
        }

        private void Subscribe()
        {
            if (player == null || _subscribed == player)
            {
                return;
            }

            Unsubscribe();
            _subscribed = player;
            player.OnLine.AddListener(Show);
            player.OnChoices.AddListener(Show);
            player.OnDialogEnded.AddListener(Hide);
            if (continueButton != null)
            {
                continueButton.onClick.AddListener(Continue);
            }
        }

        private void Unsubscribe()
        {
            if (_subscribed == null)
            {
                return;
            }

            _subscribed.OnLine.RemoveListener(Show);
            _subscribed.OnChoices.RemoveListener(Show);
            _subscribed.OnDialogEnded.RemoveListener(Hide);
            if (continueButton != null)
            {
                continueButton.onClick.RemoveListener(Continue);
            }

            _subscribed = null;
        }

        private void Show(DialogLine line)
        {
            var events = EventSystem.current;
            var selected = events != null ? events.currentSelectedGameObject : null;
            string previousOption = null;
            if (_shownLine == null)
                _previousSelection = selected;
            else if (_shownLine.Dialog == line.Dialog && _shownLine.NodeId == line.NodeId)
            {
                var index = _choiceButtons.FindIndex(button => button != null && button.gameObject == selected);
                if (index >= 0) previousOption = _shownLine.Choices[index].OptionId;
            }
            _shownLine = line;
            _shownFrame = Time.frameCount;
            _focus = null;

            if (panel != null)
            {
                panel.SetActive(true);
            }

            if (speakerText != null)
            {
                speakerText.SetActive(line.HasSpeaker);
                SetText(speakerText, line.Speaker);
            }

            SetText(bodyText, line.Text);
            ClearChoices();

            if (line.IsChoice)
            {
                foreach (var choice in line.Choices)
                {
                    AddChoice(choice);
                }
                for (var i = 0; i < _choiceButtons.Count; i++)
                {
                    var button = _choiceButtons[i];
                    var previous = _choiceButtons[(i + _choiceButtons.Count - 1) % _choiceButtons.Count];
                    var next = _choiceButtons[(i + 1) % _choiceButtons.Count];
                    ConfigureButton(button, previous, next);
                    if (_focus == null || (!string.IsNullOrEmpty(previousOption) && line.Choices[i].OptionId == previousOption))
                        _focus = button;
                }
            }

            if (continueButton != null)
            {
                continueButton.gameObject.SetActive(!line.IsChoice);
                SetText(continueButton.gameObject, line.IsLast ? closeLabel : continueLabel);
                if (!line.IsChoice)
                {
                    ConfigureButton(continueButton, null, null);
                    _focus = continueButton;
                }
            }
            SelectFocus(events);
        }

        private void Hide()
        {
            ReleaseFocus();
            ClearChoices();
            if (hideWhenIdle && panel != null && panel != gameObject)
            {
                panel.SetActive(false);
            }
        }

        private void AddChoice(DialogChoice choice)
        {
            if (choiceButtonTemplate == null)
            {
                return;
            }

            var parent = choiceContainer != null ? choiceContainer : choiceButtonTemplate.transform.parent;
            var button = Instantiate(choiceButtonTemplate, parent);
            button.gameObject.name = $"Choice {choice.Index + 1}";
            button.gameObject.SetActive(true);
            SetText(button.gameObject, choice.Text);

            var index = choice.Index;
            button.onClick.AddListener(() =>
            {
                if (_shownLine != null && Time.frameCount != _shownFrame) player.Choose(index);
            });
            _choiceButtons.Add(button);
        }

        private void Continue()
        {
            if (_shownLine != null && Time.frameCount != _shownFrame) player.Next();
        }

        private static void ConfigureButton(Button button, Button previous, Button next)
        {
            button.navigation = new Navigation
            {
                mode = Navigation.Mode.Explicit,
                selectOnUp = previous,
                selectOnLeft = previous,
                selectOnDown = next,
                selectOnRight = next,
            };

            var colors = button.colors;
            if (button.transition != Selectable.Transition.ColorTint || !colors.Equals(ColorBlock.defaultColorBlock) ||
                !(button.targetGraphic is Image image)) return;

            // The generated buttons tint the image. Give their selected state enough contrast on a dark panel.
            var tint = image.color;
            var contrast = tint.grayscale < 0.5f ? Color.white : Color.black;
            contrast.a = tint.a;
            colors.normalColor *= tint;
            colors.highlightedColor *= tint;
            colors.pressedColor *= tint;
            colors.disabledColor *= tint;
            colors.selectedColor = Color.Lerp(tint, contrast, 0.35f);
            image.color = Color.white;
            button.colors = colors;
        }

        private void SelectFocus(EventSystem events)
        {
            if (events != null && _focus != null && _focus.isActiveAndEnabled && _focus.IsInteractable())
                events.SetSelectedGameObject(_focus.gameObject);
        }

        private void LateUpdate()
        {
            var events = EventSystem.current;
            if (_shownLine == null || events == null || !events.sendNavigationEvents) return;

            var selected = events.currentSelectedGameObject;
            if (selected == null)
                SelectFocus(events);
            else if (_focus == null || selected != _focus.gameObject)
            {
                var button = selected.GetComponent<Button>();
                if (button == null || (button != continueButton && !_choiceButtons.Contains(button))) return;
                _focus = button;
            }

            // uGUI processes Submit in Update. A line shown by that press must not receive it again.
            if (_shownFrame == Time.frameCount || events.currentSelectedGameObject == null ||
                !KeyboardSubmitPressed()) return;
            ExecuteEvents.Execute(events.currentSelectedGameObject, new BaseEventData(events), ExecuteEvents.submitHandler);
        }

        private static bool KeyboardSubmitPressed()
        {
            if (ReadKeyboardSubmit != null) return ReadKeyboardSubmit();
#if ENABLE_LEGACY_INPUT_MANAGER
            return Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter);
#else
            return false;
#endif
        }

        private void ReleaseFocus()
        {
            if (_shownLine == null) return;
            _shownLine = null;
            var events = EventSystem.current;
            if (events != null)
            {
                var selected = events.currentSelectedGameObject;
                var button = selected != null ? selected.GetComponent<Button>() : null;
                if (selected == null || (button != null && (button == continueButton || _choiceButtons.Contains(button))))
                    events.SetSelectedGameObject(_previousSelection != null && _previousSelection.activeInHierarchy
                        ? _previousSelection : null);
            }
            _previousSelection = null;
            _focus = null;
        }

        private void ClearChoices()
        {
            foreach (var button in _choiceButtons)
            {
                if (button != null)
                {
                    button.gameObject.SetActive(false);
                    Destroy(button.gameObject);
                }
            }

            _choiceButtons.Clear();
        }

        private static void SetText(GameObject target, string text)
        {
            if (target == null)
            {
                return;
            }

            if (GrimoireTextTarget.TryApply(target, text))
            {
                return;
            }

            foreach (Transform child in target.transform)
            {
                if (GrimoireTextTarget.TryApply(child.gameObject, text))
                {
                    return;
                }
            }
        }
    }
}
