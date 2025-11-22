using HarmonyLib;
using InControl;
using System;
using System.Reflection;
using System.Linq;

namespace MultiphoneControl
{
    [HarmonyPatch(typeof(HeroController))]
    public static class HeroControllerPatches
    {
        private static MultiphoneControlPlugin plugin;
        private static bool bindingsInjected = false;

        public static void Initialize(MultiphoneControlPlugin pluginInstance)
        {
            plugin = pluginInstance;
        }

        [HarmonyPatch("Start")]
        [HarmonyPostfix]
        public static void Start_Postfix(HeroController __instance)
        {
            if (plugin == null || bindingsInjected) return;

            FieldInfo inputHandlerField = __instance.GetType().GetField("inputHandler", BindingFlags.Instance | BindingFlags.NonPublic);

            if (inputHandlerField == null)
            {
                plugin.LogError("Failed to find 'inputHandler' field on HeroController.");
                return;
            }

            object inputHandlerInstance = inputHandlerField.GetValue(__instance);
            if (inputHandlerInstance == null)
            {
                plugin.LogError("HeroController's 'inputHandler' field is null. Cannot get actions.");
                return;
            }

            FieldInfo inputActionsField = inputHandlerInstance.GetType()
                .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .FirstOrDefault(f => typeof(HeroActions).IsAssignableFrom(f.FieldType));

            if (inputActionsField == null)
            {
                plugin.LogError("Failed to find the HeroActions field on InputHandler instance.");
                return;
            }

            plugin.LogInfo($"Successfully found HeroActions field by type: {inputActionsField.Name}");


            if (!(inputActionsField.GetValue(inputHandlerInstance) is PlayerActionSet inputActions))
            {
                plugin.LogError("InputHandler's HeroActions field is null or not assignable to PlayerActionSet.");
                return;
            }

            plugin.LogInfo($"Successfully retrieved PlayerActionSet instance via InputHandler.");

            InjectMultiphoneBindings(inputActions);

            bindingsInjected = true;
        }

        private static void InjectMultiphoneBindings(PlayerActionSet actionSet)
        {
            Type actionsType = actionSet.GetType();

            void PatchAction(string actionFieldName, string buttonName)
            {
                var actionField = actionsType.GetField(actionFieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (actionField != null)
                {
                    if (actionField.GetValue(actionSet) is PlayerAction playerAction)
                    {
                        playerAction.AddBinding(new MultiphoneBindingSource(plugin, buttonName));
                        plugin.LogInfo($"BINDING SUCCESS: Game Action '{actionFieldName}' mapped to Source Button '{buttonName}'.");
                    }
                    else
                    {
                        plugin.LogWarning($"PlayerAction for '{actionFieldName}' is null. Binding skipped.");
                    }
                }
                else
                {
                    plugin.LogWarning($"Action field '{actionFieldName}' not found in HeroActions.");
                }
            }

            foreach (ActionButton actionButton in plugin.ActionButtons)
            {
                PatchAction(actionButton.ActionName, actionButton.ButtonName);
            }
        }
    }
}