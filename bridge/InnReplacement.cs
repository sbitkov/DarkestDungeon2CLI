using System;
using System.Collections;
using System.Collections.Generic;

using Assets.Code.Actor;
using Assets.Code.Game;
using Assets.Code.Inn;
using Assets.Code.Inn.Presentation;
using Assets.Code.Presentation;
using Assets.Code.UI.Managers;
using Assets.Code.UI.Widgets;
using Assets.Code.Utils;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DD2Bridge
{
    public sealed partial class DD2BridgePlugin
    {
        private bool _innReplacementRefreshPending;

        // A reserve recruit is not the temporary Bounty Hunter hire.
        // Match the native RestItemSlotBhv/InnReplacementScreenWidgetBhv
        // availability rules, using actual chair positions (zero-based).
        private bool TryGetInnReplacementContext(
            out InnPresentationBhv presentation,
            out PartyPresentationBhv partyPresentation,
            out IList chairs)
        {
            presentation = null;
            partyPresentation = null;
            chairs = null;
            if (!IsStableInn())
                return false;

            var game = Singleton<GameTypeMgr>.Instance;
            var inn = Singleton<InnBhv>.Instance;
            if (game == null || game.CurrentGameType != GameType.EXPEDITION ||
                game.RosterManager == null || inn == null ||
                inn.GetInnState() != InnState.WAIT_ON_PLAYER)
                return false;

            presentation = SingletonMonoBehaviour<InnPresentationBhv>.Instance;
            var ui = SingletonMonoBehaviour<CommonUiBhv>.Instance;
            if (presentation == null || ui == null ||
                !presentation.GetIsLoadingFinished() ||
                presentation.IsForcedRunEnd ||
                ui.IsConfirmationDialogActive ||
                ui.IsInnHeroReplacementScreenActive() ||
                ui.ActiveCharacterSheetActorGuid != 0)
                return false;

            var rest = GetMemberValue(presentation, "m_restWidgetBhv") as RestWidgetBhv;
            var screens = GetMemberValue(presentation, "m_innSubScreenCollectionBhv")
                as SubScreenCollectionBhv;
            partyPresentation = GetMemberValue(presentation, "m_partyPresentationBhv")
                as PartyPresentationBhv;
            if (rest == null || screens == null || partyPresentation == null ||
                !rest.IsActive() || rest.TryGetStagingItem() != null ||
                rest.IsMultiTargeting || screens.HasAnySubScreensOpen(true))
                return false;

            chairs = GetMemberValue(rest, "m_heroItemSlots") as IList;
            return chairs != null && partyPresentation.NumSpawnPositions == 4 &&
                chairs.Count >= 4;
        }

        private bool CanQueryInnReplacementBoundary()
        {
            InnPresentationBhv presentation;
            PartyPresentationBhv partyPresentation;
            IList chairs;
            return !IsInnReplacementRefreshPending() &&
                TryGetInnReplacementContext(out presentation, out partyPresentation, out chairs);
        }

        private JObject BuildInnReplacementState()
        {
            try
            {
                return BuildInnReplacementStateCore();
            }
            catch (Exception ex)
            {
                Logger.LogWarning("Inn replacement snapshot unavailable: " + ex.Message);
                return new JObject
                {
                    ["type"] = "inn_replacement_state",
                    ["frontend_state"] = "inn",
                    ["current_mode"] = "inn",
                    ["available"] = false,
                    ["blocked_reason"] = "inn_replacement_snapshot_failed",
                    ["seats"] = new JArray(),
                    ["candidates"] = new JArray(),
                    ["available_actions"] = new JArray()
                };
            }
        }

        private JObject BuildInnReplacementStateCore()
        {
            JArray seats = new JArray();
            JArray candidates = new JArray();
            JArray actions = new JArray();
            var state = new JObject
            {
                ["type"] = "inn_replacement_state",
                ["frontend_state"] = "inn",
                ["current_mode"] = "inn",
                ["available"] = false,
                ["blocked_reason"] = "inn_replacement_not_ready",
                ["seats"] = seats,
                ["candidates"] = candidates,
                ["available_actions"] = actions
            };

            InnPresentationBhv presentation;
            PartyPresentationBhv partyPresentation;
            IList chairs;
            if (IsInnReplacementRefreshPending() ||
                !TryGetInnReplacementContext(out presentation, out partyPresentation, out chairs))
                return state;

            var party = GetCurrentPartyActorGuids();
            var observed = new HashSet<uint>();
            var vacant = new List<int>();
            for (int position = 0; position < 4; position++)
            {
                var chair = chairs[position] as RestItemSlotBhv;
                var visualActor = partyPresentation.GetActorForPosition(position);
                if (chair == null || !(GetMemberValue(chair, "m_InnPosition") is int) ||
                    (int)GetMemberValue(chair, "m_InnPosition") != position)
                    return state;

                uint guid = chair.GetTargetActorGuid();
                uint visibleGuid = visualActor == null ? 0u : visualActor.GetActorGuid();
                // Do not advertise a chair until visual and roster state agree.
                if (guid != visibleGuid || (guid != 0 && !observed.Add(guid)))
                    return state;

                var plus = GetMemberValue(chair, "m_rosterAdditionHover") as GameObject;
                if (guid == 0 && chair.gameObject.activeInHierarchy &&
                    plus != null && plus.activeInHierarchy)
                    vacant.Add(position);

                var actor = guid == 0 ? null : GetHeroActorInstance(guid);
                seats.Add(new JObject
                {
                    ["slot"] = position,
                    ["actor_guid"] = guid,
                    ["actor_name"] = actor == null ? "" : actor.ActorName ?? "",
                    ["actor_data_id"] = actor == null ? "" : actor.ActorDataId ?? "",
                    ["vacant"] = guid == 0,
                    ["recruitable"] = vacant.Contains(position)
                });
            }

            if (!observed.SetEquals(party))
                return state;
            state["blocked_reason"] = party.Count == 4 ? "party_full" : "no_reserve_or_vacant_chair";
            if (vacant.Count == 0 || party.Count >= 4)
                return state;

            var offered = Singleton<GameTypeMgr>.Instance.RosterManager.GetReplacementActorGuids();
            if (offered == null)
                return state;

            // No hidden IDLE/HIRE candidates and no random preview/roll.
            var unique = new HashSet<uint>();
            foreach (uint guid in offered)
            {
                if (guid == 0 || observed.Contains(guid) || !unique.Add(guid))
                    return state;
                var actor = GetHeroActorInstance(guid);
                if (actor == null)
                    return state;
                candidates.Add(new JObject
                {
                    ["actor_guid"] = guid,
                    ["actor_name"] = actor.ActorName ?? "",
                    ["actor_data_id"] = actor.ActorDataId ?? ""
                });
            }
            if (candidates.Count == 0)
                return state;

            actions.Add(new JObject { ["action"] = "replacement", ["available"] = true, ["consumes_boundary"] = false });
            foreach (JToken candidate in candidates)
            {
                uint guid = (uint)candidate["actor_guid"];
                actions.Add(new JObject
                {
                    ["action"] = "inn_replacement_inspect", ["actor_guid"] = guid,
                    ["consumes_boundary"] = false
                });
                foreach (int slot in vacant)
                    actions.Add(new JObject
                    {
                        ["action"] = "inn_replacement_recruit", ["actor_guid"] = guid, ["slot"] = slot
                    });
            }
            // Native screen only shows the random choice when >1 candidates.
            if (candidates.Count > 1)
                foreach (int slot in vacant)
                    actions.Add(new JObject
                    {
                        ["action"] = "inn_replacement_recruit", ["actor_guid"] = 0, ["slot"] = slot
                    });

            state["available"] = true;
            state["blocked_reason"] = null;
            return state;
        }

        private void HandleInnReplacementState(BridgeRequest request)
        {
            if (!IsStableInn())
            {
                request.Response = "ERROR: reserve recruitment is only available at an inn";
                return;
            }
            QueueOutgoingMessage(BuildInnReplacementState());
            request.Response = "OK";
        }

        private bool IsOfferedInnReplacementAction(JObject state, string action, uint guid, int? slot)
        {
            if (!(bool)state["available"])
                return false;
            foreach (JToken entry in state["available_actions"])
                if ((string)entry["action"] == action &&
                    (uint?)entry["actor_guid"] == guid &&
                    (!slot.HasValue || (int?)entry["slot"] == slot.Value))
                    return true;
            return false;
        }

        private void HandleInnReplacementInspect(BridgeRequest request, string args)
        {
            uint guid;
            if (!uint.TryParse(args, out guid) || guid == 0 ||
                !IsOfferedInnReplacementAction(BuildInnReplacementState(),
                    "inn_replacement_inspect", guid, null))
            {
                request.Response = "ERROR: reserve candidate not currently offered";
                return;
            }
            var actor = GetHeroActorInstance(guid);
            if (actor == null)
            {
                request.Response = "ERROR: reserve candidate unavailable";
                return;
            }
            QueueOutgoingMessage(BuildHeroInspection(actor, "inn"));
            request.Response = "OK";
        }

        private void HandleInnReplacementRecruit(BridgeRequest request, string args)
        {
            string[] parts = (args ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            uint guid;
            int slot;
            if (parts.Length != 2 || !uint.TryParse(parts[0], out guid) ||
                !int.TryParse(parts[1], out slot) || slot < 0 || slot >= 4 ||
                !IsOfferedInnReplacementAction(BuildInnReplacementState(),
                    "inn_replacement_recruit", guid, slot))
            {
                request.Response = "ERROR: reserve candidate or vacant chair is no longer available";
                return;
            }

            InnPresentationBhv presentation;
            PartyPresentationBhv partyPresentation;
            IList chairs;
            if (!TryGetInnReplacementContext(out presentation, out partyPresentation, out chairs))
            {
                request.Response = "ERROR: inn replacement is no longer ready";
                return;
            }

            var before = new HashSet<uint>(GetCurrentPartyActorGuids());
            var roster = Singleton<GameTypeMgr>.Instance.RosterManager;
            // Native mutation used by InnReplacementActorBhv.AddHeroToParty.
            // replacingActorGuid=0 means add, never remove an existing hero.
            uint added = roster.AddReplacementActorToParty(guid, 0u, slot);
            var expected = new HashSet<uint>(before) { added };
            var after = GetCurrentPartyActorGuids();
            bool rosterConfirmed = added != 0 && !before.Contains(added) &&
                (guid == 0 || guid == added) && expected.SetEquals(after) &&
                after.Count == before.Count + 1;
            var result = new JObject
            {
                ["type"] = "inn_replacement_result",
                ["requested_actor_guid"] = guid,
                ["added_actor_guid"] = added,
                ["slot"] = slot,
                ["party_actor_guids"] = new JArray(after),
                ["roster_confirmed"] = rosterConfirmed
            };
            var addedActor = added == 0 ? null : GetHeroActorInstance(added);
            bool placementConfirmed = addedActor != null &&
                addedActor.GetIsTeamPositionSet() && addedActor.TeamPosition == slot &&
                addedActor.GetFrontRank() == slot;
            result["placement_confirmed"] = placementConfirmed;
            // Once the native call returns, report what actually changed even
            // if presentation later fails. Never invite an automatic retry.
            QueueOutgoingMessage(result);
            if (!rosterConfirmed)
            {
                request.Response = "ERROR: reserve mutation outcome inconsistent; inspect live roster before retrying";
                return;
            }

            _innReplacementRefreshPending = true;
            _innReadySent = false;
            // Native placement uses SpawnHero with the *chosen* inn position,
            // not RebuildParty alone (which takes the first free position).
            // Preserve the native spawn callback that makes the actor visible
            // and refreshes the rest widget through the replacement timeline.
            void OnSpawn(ActorBhv actor)
            {
                if (actor.GetActorGuid() != added) return;
                presentation.UnregisterSpawnActorListener(OnSpawn);
                actor.Show();
                if (!actor.SetAnimatorState("inn_hire"))
                    actor.SetAnimatorState("inn_idle");
                presentation.PlayReplacementTimeline(actor);
            }
            presentation.RegisterSpawnActorListener(OnSpawn);
            try
            {
                presentation.SpawnHero(added, slot);
                presentation.RebuildParty();
                presentation.UpdateStationedActors();
            }
            catch
            {
                presentation.UnregisterSpawnActorListener(OnSpawn);
                throw;
            }
            request.Response = placementConfirmed ? "OK" :
                "ERROR: reserve hero added but native position differs; inspect live roster before retrying";
        }

        private bool IsInnReplacementRefreshPending()
        {
            if (!_innReplacementRefreshPending)
                return false;
            if (!IsStableInn())
            {
                _innReplacementRefreshPending = false;
                return false;
            }
            var presentation = SingletonMonoBehaviour<InnPresentationBhv>.Instance;
            if (presentation == null || !presentation.GetIsLoadingFinished())
                return true;
            _innReplacementRefreshPending = false;
            return false;
        }
    }
}
