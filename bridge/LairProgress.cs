using System;

using Assets.Code.Game;
using Assets.Code.Item;
using Assets.Code.UI;
using Assets.Code.UI.Items;
using Assets.Code.UI.Screens;
using Assets.Code.UI.Managers;
using Assets.Code.Utils;

using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DD2Bridge
{
    public sealed partial class DD2BridgePlugin
    {
        private DungeonConfirmationDialogBhv _lairProgressWidget;
        private DungeonConfirmationDialogBhv _lairChoiceInFlight;
        private bool _lairProgressReadySent;

        private sealed class LairProgressBoundary
        {
            public UiScreenBhv Screen;
            public DungeonConfirmationDialogBhv Widget;
            public bool CanAdvance;
            public bool CanLeave;
        }

        private LairProgressBoundary GetStableLairProgressBoundary()
        {
            GameModeMgr modeMgr = GameModeMgr.Instance;
            if (modeMgr == null || modeMgr.IsChangingState())
            {
                return null;
            }

            // Avoid a global Unity object scan during regular combat/driving.
            // CommonUiBhv knows whether the native modal screen exists.
            if (!SingletonMonoBehaviour<CommonUiBhv>.HasInstance() ||
                !SingletonMonoBehaviour<CommonUiBhv>.Instance
                    .IsDungeonConfirmationDialogActive())
            {
                _lairChoiceInFlight = null;
                ResetLairProgressBoundary();
                return null;
            }

            // The native dialog is a modal combat presentation, not a turn
            // selection. Validate the actual active screen before announcing it.
            if (_lairChoiceInFlight != null)
            {
                if (_lairChoiceInFlight.gameObject != null &&
                    _lairChoiceInFlight.gameObject.activeInHierarchy)
                {
                    return null;
                }
                _lairChoiceInFlight = null;
            }

            LairProgressBoundary cached =
                TryBuildLairProgressBoundary(_lairProgressWidget);
            if (cached != null)
            {
                return cached;
            }

            DungeonConfirmationDialogBhv[] widgets =
                Resources.FindObjectsOfTypeAll<DungeonConfirmationDialogBhv>();
            foreach (DungeonConfirmationDialogBhv widget in widgets)
            {
                LairProgressBoundary boundary =
                    TryBuildLairProgressBoundary(widget);
                if (boundary == null)
                {
                    continue;
                }

                if (!ReferenceEquals(_lairProgressWidget, widget))
                {
                    _lairProgressWidget = widget;
                    _lairProgressReadySent = false;
                    Logger.LogInfo(
                        $"READY boundary detected: lair_progress " +
                        $"path='{GetTransformPath(widget.transform)}'");
                }

                return boundary;
            }

            ResetLairProgressBoundary();
            return null;
        }

        private LairProgressBoundary TryBuildLairProgressBoundary(
            DungeonConfirmationDialogBhv widget)
        {
            if (widget == null ||
                widget.gameObject == null ||
                !widget.gameObject.activeInHierarchy ||
                !widget.enabled)
            {
                return null;
            }

            UiScreenBhv screen =
                GetMemberValue(widget, "m_screenBhv") as UiScreenBhv;
            if (screen == null ||
                screen.gameObject == null ||
                !screen.gameObject.activeInHierarchy ||
                screen.ScreenState != UiScreenState.Open)
            {
                return null;
            }

            Action advance = GetMemberValue(widget, "m_onConfirmCmd") as Action;
            Action leave = GetMemberValue(widget, "m_onDeclineCmd") as Action;
            if (advance == null)
            {
                return null;
            }

            GameObject advanceButton =
                GetMemberValue(widget, "m_continueButton") as GameObject;
            GameObject leaveButton =
                GetMemberValue(widget, "m_declineBtn") as GameObject;

            return new LairProgressBoundary
            {
                Screen = screen,
                Widget = widget,
                CanAdvance = advanceButton != null &&
                             advanceButton.activeInHierarchy,
                CanLeave = leave != null &&
                           leaveButton != null &&
                           leaveButton.activeInHierarchy
            };
        }

        private void ResetLairProgressBoundary()
        {
            _lairProgressWidget = null;
            _lairProgressReadySent = false;
        }

        private static JArray GetLairDisplayedRewards(Transform container)
        {
            JArray rewards = new JArray();
            if (container == null)
            {
                return rewards;
            }

            // Read only the items actually presented in this native UI.
            foreach (UninteractableRewardItemBhv widget in
                container.GetComponentsInChildren<UninteractableRewardItemBhv>())
            {
                if (widget == null || !widget.gameObject.activeInHierarchy)
                {
                    continue;
                }

                IReadOnlyItemInstance item = widget.Item;
                ItemDefinition definition =
                    item == null ? null : item.GetItemDefinition();
                if (definition == null)
                {
                    continue;
                }

                rewards.Add(new JObject
                {
                    ["item_id"] = definition.m_id,
                    ["qty"] = item.GetQty()
                });
            }

            return rewards;
        }

        private JObject BuildLairProgressReadyMessage(
            LairProgressBoundary boundary)
        {
            Transform obtained =
                GetMemberValue(boundary.Widget, "m_lootedItemsContainer")
                    as Transform;
            Transform upcoming =
                GetMemberValue(boundary.Widget, "m_upcomingItemsContainer")
                    as Transform;

            JArray actions = new JArray();
            if (boundary.CanLeave)
            {
                actions.Add(new JObject
                {
                    ["action"] = "leave_lair",
                    ["consumes_boundary"] = true
                });
            }
            if (boundary.CanAdvance)
            {
                actions.Add(new JObject
                {
                    ["action"] = "continue_lair",
                    ["consumes_boundary"] = true
                });
            }

            return new JObject
            {
                ["type"] = "ready",
                ["frontend_state"] = "lair_progress",
                ["obtained_rewards"] = GetLairDisplayedRewards(obtained),
                ["upcoming_rewards"] = GetLairDisplayedRewards(upcoming),
                ["available_actions"] = actions
            };
        }

        private bool ProcessLairProgressReady()
        {
            LairProgressBoundary boundary = GetStableLairProgressBoundary();
            if (boundary == null)
            {
                return false;
            }

            if (!_lairProgressReadySent)
            {
                _lairProgressReadySent = true;
                _hostReadyCatchupRequested = false;
                JObject ready = BuildLairProgressReadyMessage(boundary);
                Logger.LogInfo("READY lair_progress");
                QueueOutgoingMessage(ready);
            }

            return true;
        }

        private bool TryProcessLairProgressCatchup()
        {
            LairProgressBoundary boundary = GetStableLairProgressBoundary();
            if (boundary == null)
            {
                return false;
            }

            _lairProgressReadySent = true;
            Logger.LogInfo("READY catch-up: lair_progress");
            QueueOutgoingMessage(BuildLairProgressReadyMessage(boundary));
            return true;
        }

        private void HandleLairProgressChoice(
            BridgeRequest request, bool advance)
        {
            LairProgressBoundary boundary = GetStableLairProgressBoundary();
            if (boundary == null)
            {
                request.Response =
                    "ERROR: lair progress window is not at an interactive boundary";
                return;
            }

            if (advance ? !boundary.CanAdvance : !boundary.CanLeave)
            {
                request.Response =
                    "ERROR: requested lair progress option is not available";
                return;
            }

            _lairChoiceInFlight = boundary.Widget;
            _lairProgressReadySent = true;
            _hostReadyCatchupRequested = false;

            Logger.LogInfo("COMMAND consumes READY boundary: lair_progress " +
                           (advance ? "continue_lair" : "leave_lair"));

            // Invoke the game's real UI callbacks, which execute its native
            // next-battle/retreat delegate and close the modal screen.
            if (advance)
            {
                boundary.Widget.OnConfirm();
            }
            else
            {
                boundary.Widget.OnDecline();
            }

            request.Response = "OK";
        }
    }
}
