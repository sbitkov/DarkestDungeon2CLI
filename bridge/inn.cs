using Assets.Code.Game;
using Assets.Code.Inn;
using Assets.Code.Utils;
using Newtonsoft.Json.Linq;

namespace DD2Bridge
{
    public sealed partial class DD2BridgePlugin
    {
        private bool _innReadySent;

        private JObject BuildInnReadyMessage()
        {
            JObject ready = new JObject
            {
                ["type"] = "ready",
                ["frontend_state"] = "inn",
                ["implemented"] = false,
                ["available_actions"] =
                    new JArray
                    {
                        new JObject
                        {
                            ["action"] = "travelogue"
                        },
                        new JObject
                        {
                            ["action"] = "end_expedition"
                        },
                        new JObject
                        {
                            ["action"] = "store"
                        },
                        new JObject
                        {
                            ["action"] = "mastery"
                        },
                        new JObject
                        {
                            ["action"] = "wainwright"
                        },
                        new JObject
                        {
                            ["action"] = "route"
                        },
                        new JObject
                        {
                            ["action"] = "hire",
                            ["available"] =
                                CanUseInnHire() &&
                                Singleton<InnBhv>.Instance.GetHireActorGuids().Count > 0
                        },
                        new JObject
                        {
                            ["action"] = "inn_items"
                        },
                        new JObject
                        {
                            ["action"] = "embark",
                            ["available"] =
                                Singleton<InnBhv>.Instance != null &&
                                Singleton<InnBhv>.Instance.GetCanEmbark(),
                            ["blocked_reason"] =
                                (Singleton<InnBhv>.Instance != null &&
                                 Singleton<InnBhv>.Instance.GetCanEmbark())
                                    ? null
                                    : "no_route_selected"
                        }
                    }
            };
            // Keep this an inn query, not an artificial frontend transition.
            JObject replacement = BuildInnReplacementState();
            ready["replacement"] = replacement;
            JArray actions = (JArray)ready["available_actions"];
            if ((bool)replacement["available"])
            {
                foreach (JToken action in replacement["available_actions"])
                    actions.Add(action.DeepClone());
            }
            else
            {
                actions.Add(new JObject
                {
                    ["action"] = "replacement",
                    ["available"] = true,
                    ["recruitment_available"] = false,
                    ["recruitment_blocked_reason"] = replacement["blocked_reason"].DeepClone(),
                    ["consumes_boundary"] = false
                });
            }
            return ready;
        }

        private bool IsStableInn()
        {
            GameModeMgr mgr = GameModeMgr.Instance;

            return
                mgr != null &&
                !mgr.IsChangingState() &&
                GameModeMgr.CurrentMode == GameModeType.INN;
        }

        private void ProcessInnReady()
        {
            if (!IsStableInn())
            {
                _innReadySent = false;
                _innReplacementRefreshPending = false;
                return;
            }

            if (IsInnReplacementRefreshPending())
                return;

            if (_innEmbarkReturnPending)
            {
                if (_confirmationChoiceInFlight != null)
                {
                    return;
                }

                _innEmbarkReturnPending = false;
                _innReadySent = false;
            }

            if (_innReadySent)
            {
                return;
            }

            _innReadySent = true;
            _hostReadyCatchupRequested = false;

            Logger.LogInfo("READY inn");

            QueueOutgoingMessage(
                BuildInnReadyMessage());
        }

        private bool TryProcessInnCatchup()
        {
            if (!IsStableInn())
            {
                return false;
            }

            if (IsInnReplacementRefreshPending())
                return true;

            _innReadySent = true;

            Logger.LogInfo("READY catch-up: inn");

            QueueOutgoingMessage(
                BuildInnReadyMessage());

            return true;
        }
    }
}