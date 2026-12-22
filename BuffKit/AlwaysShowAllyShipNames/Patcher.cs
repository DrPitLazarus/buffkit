using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using Muse.Goi2.Entity;

namespace BuffKit.AlwaysShowAllyShipNames
{
    [HarmonyPatch]
    internal static class Patcher
    {
        private static bool _enabled = true;
        private static bool _firstPrepare = true;

        private static void Prepare()
        {
            if (!_firstPrepare) return;
            _firstPrepare = false;

            Settings.Settings.Instance.AddEntry("misc", "always display ally ship names", v => _enabled = v, _enabled);
        }

        private static bool ShouldShowScopeOverlay(UIOverlayManager overlay, Ship ship)
        {
            if (UIManager.ScopeMode)
                return true;

            if (!_enabled || overlay == null || ship == null)
                return false;

            if (ship.Side != overlay.localSide || !ship.IsHumanControlled)
                return false;

            var local = NetworkedPlayer.Local;
            if (local == null || local.WaitingForRespawn)
                return false;

            var localShip = local.CurrentShip;
            if (localShip == null || localShip.IsDead || ship == localShip)
                return false;

            var gameMode = Mission.Instance?.Map?.GameMode;
            return gameMode.HasValue && RegionGameModeUtil.IsCoop(gameMode.Value);
        }

        [HarmonyPatch(typeof(UIOverlayManager), nameof(UIOverlayManager.UpdateHighlightSpotting))]
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> UpdateHighlightSpotting_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            var patched = new List<CodeInstruction>(original.Count + 2);

            var scopeModeGetter = AccessTools.PropertyGetter(typeof(UIManager), nameof(UIManager.ScopeMode));
            var cargoGetter = AccessTools.PropertyGetter(typeof(Ship), nameof(Ship.Cargo));
            var helperMethod = AccessTools.Method(typeof(Patcher), nameof(ShouldShowScopeOverlay));

            if (scopeModeGetter == null || cargoGetter == null || helperMethod == null)
            {
                MuseLog.Error("AlwaysShowAllyShipNames: Failed to resolve methods for UIOverlayManager.UpdateHighlightSpotting transpiler");
                return original;
            }

            var replaced = 0;
            for (var i = 0; i < original.Count; i++)
            {
                var instr = original[i];
                if (i >= 5 &&
                    instr.Calls(scopeModeGetter) &&
                    original[i - 4].Calls(cargoGetter) &&
                    original[i - 5].IsLdloc())
                {
                    var ldThis = new CodeInstruction(OpCodes.Ldarg_0);
                    ldThis.labels.AddRange(instr.labels);
                    ldThis.blocks.AddRange(instr.blocks);

                    var ldShip = new CodeInstruction(original[i - 5].opcode, original[i - 5].operand);
                    var callHelper = new CodeInstruction(OpCodes.Call, helperMethod);

                    patched.Add(ldThis);
                    patched.Add(ldShip);
                    patched.Add(callHelper);
                    replaced++;
                }
                else
                {
                    patched.Add(instr);
                }
            }

            if (replaced != 1)
            {
                MuseLog.Error($"AlwaysShowAllyShipNames: Failed to patch UIOverlayManager.UpdateHighlightSpotting (replaced={replaced})");
                return original;
            }

            return patched;
        }
    }
}
