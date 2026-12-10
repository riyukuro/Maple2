using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.Model.Metadata;
using Maple2.Tools;
using static System.Char;
// ReSharper disable HeuristicUnreachableCode
#pragma warning disable CS0162 // Unreachable code detected

namespace Maple2.File.Ingest.Mapper;

public class TriggerMapper : TypeMapper<TriggerMetadata> {
    private readonly M2dReader dataReader;
    private readonly M2dReader? playedReader;
    // The pack the trigger being mapped comes from: its imports are read from the same pack.
    private M2dReader reader;

    public TriggerMapper(M2dReader reader, M2dReader? playedReader = null) {
        dataReader = reader;
        this.reader = reader;
        this.playedReader = playedReader;
    }

    // The trigger files to map and the pack each is read from: the played client's copy of a file when it has one,
    // else the data pack's. The client the players run is the one whose scripts the maps were built for: the data
    // folder's pack is an older build (KR: 54 files only in the played client, among them whole maps, and 294 that
    // differ in more than whitespace, such as 02000410's dungeon missions 24090003/04/07 where the played client
    // sends 24090013/14/17, the ids of its dungeonmission rows). Files only the data pack has are kept. Names match
    // case-insensitively.
    public static List<(string Name, bool Played)> Pick(IEnumerable<string> dataNames, IEnumerable<string>? playedNames) {
        var picked = new List<(string Name, bool Played)>();
        var played = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in playedNames ?? []) {
            if (name.StartsWith("trigger/", StringComparison.OrdinalIgnoreCase) && played.Add(name)) {
                picked.Add((name, true));
            }
        }
        foreach (string name in dataNames) {
            if (name.StartsWith("trigger/", StringComparison.OrdinalIgnoreCase) && !played.Contains(name)) {
                picked.Add((name, false));
            }
        }
        return picked;
    }

    protected override IEnumerable<TriggerMetadata> Map() {
        List<(string Name, bool Played)> picked = Pick(dataReader.Files.Select(file => file.Name), playedReader?.Files.Select(file => file.Name));
        if (playedReader != null) {
            Console.WriteLine($"triggers: {picked.Count(pick => pick.Played)} from the played client, {picked.Count(pick => !pick.Played)} only in the data pack");
        }
        var entries = new Dictionary<(bool Played, string Name), PackFileEntry>();
        foreach (PackFileEntry entry in dataReader.Files) entries.TryAdd((false, entry.Name), entry);
        foreach (PackFileEntry entry in playedReader?.Files ?? []) entries.TryAdd((true, entry.Name), entry);
        foreach ((string name, bool fromPlayed) in picked) {
            reader = fromPlayed ? playedReader! : dataReader;
            PackFileEntry file = entries[(fromPlayed, name)];
            // get the folder name from the file path after "trigger/"
            string[] filePath = file.Name["trigger/".Length..].Split('/');
            string folderName = filePath[0];
            string triggerName = filePath[1].Split(".")[0]; // remove the file extension

            XmlDocument xmlDoc = reader.GetXmlDocument(file);

            List<string> importPaths = ExtractImportPaths(xmlDoc);

            Dictionary<string, XmlNode> importedStates = LoadImportedStates(importPaths);

            MergeImportedStates(xmlDoc, importedStates);

            XmlNodeList? importNodeList = xmlDoc.SelectNodes("//import");
            if (importNodeList is not null) {
                var toRemove = importNodeList.Cast<XmlNode>().ToList();
                foreach (XmlNode n in toRemove) {
                    n.ParentNode?.RemoveChild(n);
                }
            }

            string normalizedXml = NormalizeTriggerXmlNames(xmlDoc);

            var trigger = new TriggerMetadata(folderName, triggerName, normalizedXml);

            if (Constant.DebugTriggers) { // for debugging purposes
                string filePathName = Path.Combine(Paths.DEBUG_TRIGGERS_DIR, folderName, $"{triggerName}.xml");
                Directory.CreateDirectory(Path.GetDirectoryName(filePathName)!);

                var formattedXml = new XmlDocument();
                formattedXml.LoadXml(normalizedXml);
                var settings = new XmlWriterSettings {
                    Indent = true,
                    NewLineOnAttributes = false,
                    OmitXmlDeclaration = true,
                };

                using var writer = XmlWriter.Create(filePathName, settings);
                formattedXml.Save(writer);
            }
            yield return trigger;
        }
    }

    private List<string> ExtractImportPaths(XmlDocument xml) {
        var importPaths = new List<string>();
        XmlNodeList? importNodes = xml.SelectNodes("//import");
        if (importNodes != null) {
            foreach (XmlNode importNode in importNodes) {
                string? raw = importNode.Attributes?["path"]?.Value;
                if (string.IsNullOrWhiteSpace(raw)) {
                    continue;
                }

                string path = raw.Replace('\\', '/');

                // Convert relative asset path to pack path
                if (path.StartsWith("./")) path = path[2..];
                string triggerPath = path.Replace("Data/Xml/Trigger/", "trigger/", StringComparison.OrdinalIgnoreCase);
                if (!triggerPath.StartsWith("trigger/")) {
                    // Fallback: if it didn't map above but looks like a direct file name, prefix it
                    if (!triggerPath.Contains('/')) {
                        triggerPath = $"trigger/{triggerPath}";
                    }
                }

                importPaths.Add(triggerPath);
            }
        }

        return importPaths;
    }

    private Dictionary<string, XmlNode> LoadImportedStates(List<string> importPaths) {
        var importedStates = new Dictionary<string, XmlNode>(StringComparer.Ordinal);

        foreach (string importPath in importPaths) {
            try {
                // Find the imported file in the reader
                string? importName = MatchImport(reader.Files.Select(f => f.Name), importPath, Console.WriteLine);
                if (importName == null) continue;
                PackFileEntry importFile = reader.Files.First(f => f.Name == importName);

                XmlDocument importDoc = reader.GetXmlDocument(importFile);

                XmlNodeList? stateNodes = importDoc.SelectNodes("//state");
                if (stateNodes != null) {
                    foreach (XmlNode stateNode in stateNodes) {
                        string? stateName = stateNode.Attributes?["name"]?.Value;
                        if (!string.IsNullOrEmpty(stateName)) {
                            // last-in wins (later imports can override earlier ones)
                            importedStates[stateName] = stateNode;
                        }
                    }
                }
            } catch (Exception ex) {
                Console.WriteLine($"Warning: Failed to load import {importPath}: {ex.Message}");
            }
        }

        return importedStates;
    }

    // The pack file an import names: the full path, case-insensitively, first; else a file of the same name in
    // any folder. When that fallback has more than one candidate, the first is taken and the choice is logged.
    public static string? MatchImport(IEnumerable<string> names, string importPath, Action<string>? log = null) {
        string path = importPath.Replace('\\', '/').TrimStart('/');
        string fileName = '/' + Path.GetFileName(path);
        string? byName = null;
        int byNameCount = 0;
        foreach (string name in names) {
            if (name.Equals(path, StringComparison.OrdinalIgnoreCase)) {
                return name;
            }
            if (name.EndsWith(fileName, StringComparison.OrdinalIgnoreCase)) {
                byName ??= name;
                byNameCount++;
            }
        }

        if (byNameCount > 1) {
            log?.Invoke($"Warning: import {importPath} has no exact path match; {byNameCount} files share its name, using {byName}");
        }
        return byName;
    }

    private void MergeImportedStates(XmlDocument mainXml, Dictionary<string, XmlNode> importedStates) {
        XmlElement? rootNode = mainXml.DocumentElement;
        if (rootNode == null) return;

        foreach ((string stateName, XmlNode importedState) in importedStates) {
            // Check if state already exists in main XML
            XmlNode? existing = mainXml.SelectSingleNode($"//state[@name='{stateName}']");
            if (existing == null) {
                XmlNode importedNode = mainXml.ImportNode(importedState, true);
                rootNode.AppendChild(importedNode);
            }
        }
    }

    private static readonly Dictionary<string, string> SubStart = new() {
        { "1st", "First" },
        { "2nd", "Second" },
        { "3rd", "Third" },
        { "4th", "Fourth" },
        { "5th", "Fifth" },
        { "6th", "Sixth" },
        { "7th", "Seventh" },
    };

    public static string NormalizeTriggerXmlNames(XmlDocument xml) {
        // check for state nodes with feature attributes and remove disabled ones
        List<XmlNode> nodesToRemove = new List<XmlNode>();
        foreach (XmlNode node in xml.SelectNodes("//state")!) {
            XmlAttribute? featureAttr = node.Attributes?["feature"];
            if (featureAttr != null && !FeatureLocaleFilter.FeatureEnabled(featureAttr.Value)) {
                nodesToRemove.Add(node);
            }
        }

        // Check for action nodes with feature attributes and remove disabled ones
        foreach (XmlNode node in xml.SelectNodes("//action")!) {
            XmlAttribute? featureAttr = node.Attributes?["feature"];
            if (featureAttr != null && !FeatureLocaleFilter.FeatureEnabled(featureAttr.Value)) {
                nodesToRemove.Add(node);
            }
        }

        // Check for condition nodes with feature attributes and remove disabled ones
        foreach (XmlNode node in xml.SelectNodes("//condition")!) {
            XmlAttribute? featureAttr = node.Attributes?["feature"];
            if (featureAttr != null && !FeatureLocaleFilter.FeatureEnabled(featureAttr.Value)) {
                nodesToRemove.Add(node);
            }
        }

        // Remove disabled feature nodes
        foreach (XmlNode node in nodesToRemove) {
            node.ParentNode?.RemoveChild(node);
        }

        // Continue with the existing normalization logic
        foreach (XmlNode node in xml.SelectNodes("//state")!) {
            XmlAttribute? attr = node.Attributes?["name"];
            Debug.Assert(attr?.Value != null, "Unable to find name param");
            attr.Value = FixClassName(attr.Value);
        }

        foreach (XmlNode node in xml.SelectNodes("//transition")!) {
            XmlAttribute? attr = node.Attributes?["state"];
            Debug.Assert(attr?.Value != null, "Unable to find state param");
            attr.Value = FixClassName(attr.Value);
        }

        foreach (XmlNode node in xml.SelectNodes("//action")!) {
            string actionName = string.Empty;
            List<XmlAttribute> nodeParams = [];
            foreach (XmlAttribute? attribute in node.Attributes!) {
                if (attribute is null) continue;
                if (attribute.Name is "name") {
                    attribute.Value = Translate(attribute.Value, TriggerTranslate.TranslateAction);
                    actionName = attribute.Value;
                    continue;
                }

                nodeParams.Add(attribute);
            }

            // Without an override entry (the live-only names) the parameters are still snake-cased, as the server reads them.
            if (!TriggerDefinitionOverride.ActionOverride.TryGetValue(actionName, out TriggerDefinitionOverride? overrideValue)) {
                RenameParams(xml, node, nodeParams, null);
                continue;
            }

            if (overrideValue.FunctionSplitter is not null) {
                string? splitterValue = nodeParams.FirstOrDefault(x => x.Name == overrideValue.FunctionSplitter)?.Value;
                TriggerDefinitionOverride? split = SplitOverride(overrideValue, splitterValue);
                if (split is null) {
                    // An unknown variant: leave the action as it is (the server logs it as unknown) instead of throwing.
                    Console.WriteLine($"Trigger action {actionName}: no variant for {overrideValue.FunctionSplitter}={splitterValue}");
                    continue;
                }
                overrideValue = split;
                node.Attributes["name"]!.Value = overrideValue.Name;
            }

            RenameParams(xml, node, nodeParams, overrideValue.Names);

            // The skip target is a state name: fix it like the state and transition names, or it is never found.
            // An empty target clears the skip (SetSkip(""), CinematicPacket.ClearSkip): it stays empty, as FixClassName
            // would turn it into "State". set_state's states list names states too.
            if (node.Attributes["name"]?.Value is "set_skip" or "set_scene_skip" && node.Attributes["state"] is { } skipState) {
                skipState.Value = string.IsNullOrWhiteSpace(skipState.Value) ? string.Empty : FixClassName(skipState.Value);
            } else if (node.Attributes["name"]?.Value == "set_state" && node.Attributes["states"] is { } setStates) {
                setStates.Value = string.Join(",", setStates.Value.Split(',')
                    .Select(name => string.IsNullOrWhiteSpace(name) ? name : FixClassName(name.Trim())));
            }
        }

        foreach (XmlNode node in xml.SelectNodes("//condition")!) {
            string conditionName = string.Empty;
            List<XmlAttribute> nodeParams = [];
            foreach (XmlAttribute? attribute in node.Attributes!) {
                if (attribute is null) continue;
                if (attribute.Name is "name") {
                    conditionName = attribute.Value;
                    continue;
                }

                nodeParams.Add(attribute);
            }

            if (conditionName.StartsWith('!')) {
                XmlAttribute negateAttribute = xml.CreateAttribute("negate");
                negateAttribute.Value = "true";
                node.Attributes.Append(negateAttribute);
            }

            conditionName = conditionName.TrimStart('!');
            node.Attributes["name"]!.Value = Translate(conditionName, TriggerTranslate.TranslateCondition);

            if (!TriggerDefinitionOverride.ConditionOverride.TryGetValue(node.Attributes["name"]!.Value, out TriggerDefinitionOverride? overrideValue)) {
                RenameParams(xml, node, nodeParams, null);
                continue;
            }
            if (overrideValue.Name != node.Attributes["name"]!.Value) {
                node.Attributes["name"]!.Value = overrideValue.Name;
            }
            RenameParams(xml, node, nodeParams, overrideValue.Names);
        }

        TriggerScriptFixes.Apply(xml);
        return xml.OuterXml;
    }

    // Renames each parameter to its override name, else to its snake_case form; names already in snake_case stay.
    private static void RenameParams(XmlDocument xml, XmlNode node, List<XmlAttribute> nodeParams, Dictionary<string, string>? names) {
        foreach (XmlAttribute xmlAttribute in nodeParams) {
            string snake = TriggerTranslate.ToSnakeCase(xmlAttribute.Name);
            string? newName = null;
            names?.TryGetValue(snake, out newName);
            if (newName is null) {
                if (xmlAttribute.Name == snake) continue;
                newName = snake;
            }

            node.Attributes!.Remove(xmlAttribute);
            XmlAttribute newAttribute = xml.CreateAttribute(newName);
            newAttribute.Value = xmlAttribute.Value;
            node.Attributes.Append(newAttribute);
        }
    }

    // The variant of a split action: the one its splitter value names; with no splitter value, the first
    // variant (the splitter's own entry has no parameter types to take a default from).
    private static TriggerDefinitionOverride? SplitOverride(TriggerDefinitionOverride splitter, string? value) {
        if (value is null) {
            return splitter.FunctionLookup.Values.FirstOrDefault();
        }
        return splitter.FunctionLookup.GetValueOrDefault(value);
    }

    [return: NotNullIfNotNull(nameof(name))]
    private static string? FixClassName(string? name) {
        if (name == null) {
            return null;
        }
        if (string.IsNullOrWhiteSpace(name)) {
            return "State";
        }

        // Reserved Keywords
        switch (name) {
            case "None":
                return "StateNone";
            case "True":
                return "StateTrue";
            case "False":
                return "StateFalse";
            case "del":
                return "StateDelete";
        }

        name = name.Replace("-", "To").Replace(" ", "_").Replace(".", "_");
        foreach ((string key, string value) in SubStart) {
            if (name.StartsWith(key)) {
                name = name.Replace(key, value);
                break;
            }
        }

        string prefix = "";
        while (name.Length > 0 && !IsLetter(name[0])) {
            if (name[0] != '_') {
                prefix += name[0];
            }
            name = name[1..];
        }

        // name is already valid
        if (prefix.Length == 0) {
            return name;
        }
        if (name.Length == 0) {
            return $"State{prefix}";
        }

        return !IsLetter(name[^1]) ? $"{name}_{prefix}" : $"{name}{prefix}";
    }

    [return: NotNullIfNotNull(nameof(name))]
    private static string? Translate(string? name, Func<string, string> translator) {
        if (name == null) {
            return null;
        }

        var builder = new StringBuilder();
        foreach (string split in name.Split('_', ' ')) {
            builder.Append(translator(split));
        }

        return TriggerTranslate.ToSnakeCase(builder.ToString());
    }
}
