using System.Diagnostics.CodeAnalysis;
using System.Xml;
using Caching;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Trigger.Helpers;
using Maple2.Tools;
using Serilog;
using static Maple2.Server.Game.Trigger.Helpers.Trigger;
// ReSharper disable HeuristicUnreachableCode
#pragma warning disable CS0162 // Unreachable code detected

namespace Maple2.Server.Game.Util;

public class TriggerCache : LRUCache<(string, string), Trigger.Helpers.Trigger> {
    private const int CacheSize = 5000; // ~5k total triggers
    private readonly TriggerScriptMetadata triggerMetadata;
    public TriggerCache(TriggerScriptMetadata triggerMetadata) : base(CacheSize, (int) (CacheSize * 0.05)) {
        this.triggerMetadata = triggerMetadata;
    }

    public bool TryGet(string mapXBlock, string triggerName, [NotNullWhen(true)] out Trigger.Helpers.Trigger? trigger) {
        if (TryGet((mapXBlock, triggerName), out trigger)) {
            return true;
        }

        if (!Constant.DebugTriggers) {
            if (triggerMetadata.TryGet(mapXBlock, triggerName, out TriggerMetadata? metadata)) {
                try {
                    var document = new XmlDocument();
                    document.LoadXml(metadata.Xml);
                    trigger = ParseTrigger(mapXBlock, triggerName, document);
                    AddReplace((mapXBlock, triggerName), trigger);
                    return true;
                } catch (Exception ex) {
                    Log.Error(ex, "Failed to parse trigger {TriggerName} in {MapXBlock}.", triggerName, mapXBlock);
                }
            } else {
                Log.Error("Trigger {TriggerName} not found in {MapXBlock}.", triggerName, mapXBlock);
            }
        } else {
            string triggerFilePath = Path.Combine(Paths.DEBUG_TRIGGERS_DIR, mapXBlock, triggerName + ".xml");
            if (!File.Exists(triggerFilePath)) {
                throw new ArgumentException($"You are running DebugTriggers, but the trigger file does not exist: {triggerFilePath}");
            }
            var document = new XmlDocument();
            document.LoadXml(File.ReadAllText(triggerFilePath));
            trigger = ParseTrigger(mapXBlock, triggerName, document);
            // dont add to cache in debug mode
            return true;
        }

        trigger = null;
        return false;
    }

    // An action whose attributes do not read (a bad id list) is logged with its script, state, name and attributes and
    // left out: the rest of the script still loads and runs. A condition whose attributes do not read throws instead,
    // so the whole script is not loaded: a state without one of its conditions, or an all_of without one of its parts,
    // would take its transition and run its actions when the script says it should not (an all_of left with no part
    // passes on every tick). The same text goes to failures when given. A condition without a name or with an unknown
    // one is still skipped with an error (no KR or NA script has one).
    internal static Trigger.Helpers.Trigger ParseTrigger(string xBlock, string triggerName, XmlDocument doc, ICollection<string>? failures = null) {
        XmlElement? root = doc.DocumentElement;
        if (root is null || root.Name != "ms2") {
            throw new ArgumentException("Trigger XML must have a root element named <ms2>.");
        }
        XmlNodeList? stateNodes = root.SelectNodes("state");
        if (stateNodes is null) {
            throw new ArgumentException("Trigger XML must contain at least one <state> element.");
        }

        List<State> states = [];
        foreach (XmlNode stateNode in stateNodes) {
            if (stateNode is not XmlElement stateElement || !stateElement.HasAttribute("name")) {
                continue;
            }

            string stateName = stateElement.GetAttribute("name");

            State.OnEnter? onEnter = null;
            XmlNode? onEnterNode = stateElement.SelectSingleNode("onEnter");
            if (onEnterNode != null) {
                LinkedList<IAction> onEnterActions = ParseActions(onEnterNode, stateName, triggerName, xBlock, "onEnter", failures);

                XmlNode? transitionNode = onEnterNode.SelectSingleNode("transition");

                string? nextStateName = null;
                if (transitionNode is { Attributes: not null }) {
                    nextStateName = transitionNode.Attributes["state"]?.Value;
                }

                onEnter = new State.OnEnter(onEnterActions, nextStateName);
            }

            LinkedList<ICondition> conditions = [];
            XmlNodeList? conditionNodes = stateElement.SelectNodes("condition");
            if (conditionNodes != null) {
                foreach (XmlNode conditionXmlNode in conditionNodes) {
                    XmlNode conditionNode = conditionXmlNode;
                    string? conditionName = conditionNode.Attributes?["name"]?.Value;
                    if (conditionName is null) {
                        Log.Error("Condition in trigger state '{StateName}' for trigger '{TriggerName}' in {MapXBlock} must have a 'name' attribute.", stateName, triggerName, xBlock);
                        continue;
                    }
                    TriggerFunctionMapping.ConditionMap.TryGetValue(conditionName, out Func<XmlAttributeCollection?, ICondition>? conditionMap);
                    if (conditionMap == null) {
                        Log.Error("Unknown condition type '{ConditionType}' in trigger state '{StateName}' for trigger '{TriggerName}' in {MapXBlock}", conditionName, stateName, triggerName, xBlock);
                        continue;
                    }

                    ICondition condition = BuildCondition(conditionMap, "condition", conditionName, conditionNode, stateName, triggerName, xBlock, failures);
                    if (condition is IGroupCondition group) {
                        // <condition name="all_of"><group><condition .../>...</group><transition/><action/></condition>:
                        // the inner conditions are the group's, the transition and actions stay on the outer node.
                        XmlNode? groupNode = conditionNode.SelectSingleNode("group");
                        if (groupNode is null) {
                            Log.Error("Group condition in trigger state '{StateName}' for trigger '{TriggerName}' must have a <group> element in {MapXBlock}", stateName, triggerName, xBlock);
                            continue;
                        }

                        group.Conditions = ParseGroupConditions(groupNode, stateName, triggerName, xBlock, failures);
                    }

                    XmlNode? transitionNode = conditionNode.SelectSingleNode("transition");
                    if (transitionNode is { Attributes: not null }) {
                        string? nextStateName = transitionNode.Attributes["state"]?.Value;
                        if (nextStateName is not null) {
                            condition.NextState = nextStateName;
                        }
                    }

                    LinkedList<IAction> actions = ParseActions(conditionNode, stateName, triggerName, xBlock, "condition", failures);
                    condition.Actions = actions;
                    conditions.AddLast(condition);
                }
            }

            State.OnExit? onExit = null;
            XmlNode? onExitNode = stateElement.SelectSingleNode("onExit");
            if (onExitNode != null) {
                LinkedList<IAction> onExitActions = ParseActions(onExitNode, stateName, triggerName, xBlock, "onExit", failures);

                onExit = new State.OnExit(onExitActions);
            }

            states.Add(new State(stateName, conditions, onEnter, onExit));
        }

        return new Trigger.Helpers.Trigger(states);
    }

    // The inner conditions of a group. Shipped groups hold plain conditions only (no transition, no action, no
    // nested group).
    private static LinkedList<ICondition> ParseGroupConditions(XmlNode groupNode, string stateName, string triggerName, string xBlock, ICollection<string>? failures) {
        LinkedList<ICondition> conditions = [];
        foreach (XmlNode node in groupNode.SelectNodes("condition")!) {
            string? name = node.Attributes?["name"]?.Value;
            if (name is null || !TriggerFunctionMapping.ConditionMap.TryGetValue(name, out Func<XmlAttributeCollection?, ICondition>? map)) {
                Log.Error("Unknown condition type '{ConditionType}' in a group of trigger state '{StateName}' for trigger '{TriggerName}' in {MapXBlock}", name, stateName, triggerName, xBlock);
                continue;
            }
            conditions.AddLast(BuildCondition(map, "group condition", name, node, stateName, triggerName, xBlock, failures));
        }
        return conditions;
    }

    // One condition, or, when its attributes do not read, the throw that drops the script (see ParseTrigger). An
    // ArgumentException: the test trigger loader (TestTriggers.Load) reports it as a script that does not parse.
    private static ICondition BuildCondition(Func<XmlAttributeCollection?, ICondition> map, string kind, string name, XmlNode node, string stateName, string triggerName, string xBlock, ICollection<string>? failures) {
        try {
            return map(node.Attributes);
        } catch (Exception ex) {
            string text = $"{xBlock}/{triggerName} state '{stateName}' {kind} '{name}' ({Attributes(node)}): {ex.Message}; the script is not loaded";
            failures?.Add(text);
            throw new ArgumentException(text, ex);
        }
    }

    private static LinkedList<IAction> ParseActions(XmlNode parentNode, string stateName, string triggerName, string xBlock, string context, ICollection<string>? failures) {
        LinkedList<IAction> actions = [];
        foreach (XmlNode actionNode in parentNode.SelectNodes("action")!) {
            string? actionName = actionNode.Attributes?["name"]?.Value;
            if (actionName is null) {
                Log.Error("Action in {Context} of trigger state '{StateName}' for trigger '{TriggerName}' in {MapXBlock} must have a 'name' attribute.", context, stateName, triggerName, xBlock);
                continue;
            }
            TriggerFunctionMapping.ActionMap.TryGetValue(actionName, out Func<XmlAttributeCollection?, IAction>? actionMap);
            if (actionMap == null) {
                Log.Error("Unknown action type '{ActionType}' in {Context} of trigger state '{StateName}' for trigger '{TriggerName}' in {MapXBlock}", actionName, context, stateName, triggerName, xBlock);
                continue;
            }
            try {
                actions.AddLast(actionMap(actionNode.Attributes));
            } catch (Exception ex) {
                ReportFailure(failures, "action", actionName, actionNode, stateName, triggerName, xBlock, ex);
            }
        }
        return actions;
    }

    private static string Attributes(XmlNode node) {
        return string.Join(' ', node.Attributes?.Cast<XmlAttribute>().Where(attribute => attribute.Name != "name").Select(attribute => $"{attribute.Name}=\"{attribute.Value}\"") ?? []);
    }

    private static void ReportFailure(ICollection<string>? failures, string kind, string name, XmlNode node, string stateName, string triggerName, string xBlock, Exception ex) {
        string attributes = Attributes(node);
        Log.Error("Left out {Kind} '{Name}' ({Attributes}) in state '{StateName}' of trigger '{TriggerName}' in {MapXBlock}: {Reason}", kind, name, attributes, stateName, triggerName, xBlock, ex.Message);
        failures?.Add($"{xBlock}/{triggerName} state '{stateName}' {kind} '{name}' ({attributes}): {ex.Message}");
    }
}
