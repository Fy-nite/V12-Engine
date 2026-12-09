using System;
using System.Collections.Generic;
using System.Drawing;
using V12.Core.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Components;
using V12.Core.Interfaces;
using V12.Core.Interfaces.Renderer;

namespace V12.WorldML
{
    public class WorldMLParser
    {
        private static readonly Regex _interpRegex = new(@"\$\{(\w+)\}", RegexOptions.Compiled);

        // Ambiguous short type names warn once per name, not per element.
        private static readonly HashSet<string> _ambiguousWarned = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object _ambiguousGate = new();

        private static bool MarkAmbiguousWarned(string typeName)
        {
            lock (_ambiguousGate)
                return _ambiguousWarned.Add(typeName);
        }

        /// <summary>Optional template provider for <c>template="name"</c> and <c>&lt;Instance&gt;</c> support.</summary>
        public ITemplateProvider TemplateProvider { get; set; }

        /// <summary>
        /// Parse a world description from an XML string.
        /// </summary>
        private IWorldElement _parseTask;
        IWorldElement LoadElementFromXml(string xml, IWorldElement parent)
        {
            var el = Parse(xml);   // single-root Element
            parent.AddChild(el);
            return el;
        }
        public IWorldElement Parse(string xml)
        {
            using var _zone = V12Profiler.BeginZone("WorldML.Parse", V12Profiler.Colors.Engine);

            if (string.IsNullOrWhiteSpace(xml))
            {
                throw new ArgumentException("XML content is empty or whitespace. Ensure the resource or file was loaded correctly.");
            }

            var doc = new XmlDocument();
            try
            {
                doc.LoadXml(xml);
            }
            catch (XmlException first)
            {
                // A declaration cannot be wrapped in a fragment, so retry only
                // when the input is actually a fragment. The original error is
                // reported either way; the retry message alone hid it.
                bool recovered = false;
                if (!xml.TrimStart().StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        doc.LoadXml($"<World>{xml}</World>");
                        recovered = true;
                    }
                    catch (XmlException)
                    {
                    }
                }

                if (!recovered)
                {
                    var preview = xml.Length > 200 ? xml.Substring(0, 200) + "..." : xml;
                    throw new XmlException($"Failed to parse XML input: {first.Message} Preview: {preview}", first);
                }
            }

            var root = doc.DocumentElement;
            Console.WriteLine("Loaded XML document with root: " + root?.Name);
            //Console.WriteLine("XML Contenets:" + Environment.NewLine + doc.OuterXml);
            if (root == null) throw new Exception("Invalid XML: No root element found.");
            var worldName = GetAttr(root, "name") ?? GetAttr(root, "WorldName") ?? "World";
            var world = new Element(worldName);

            // Collect inline <Templates> before parsing elements
            if (TemplateProvider is WorldTemplateProvider wtp)
            {
                foreach (XmlNode child in root.ChildNodes)
                {
                    if (child.NodeType != XmlNodeType.Element) continue;
                    if (string.Equals(child.Name, "Templates", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (XmlNode tmpl in child.ChildNodes)
                        {
                            if (tmpl.NodeType != XmlNodeType.Element) continue;
                            if (string.Equals(tmpl.Name, "Template", StringComparison.OrdinalIgnoreCase))
                                wtp.AddInline(tmpl);
                        }
                    }
                }
            }

            // Parse root child elements
            foreach (XmlNode child in root.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element) continue;
                if (string.Equals(child.Name, "Templates", StringComparison.OrdinalIgnoreCase))
                    continue;
                var elem = ParseElement(child, world, null);
            }

            return world;


        }

        /// <summary>
        /// Load and parse XML file from disk.
        /// </summary>
        public IWorldElement ParseFile(string path)
        {
            var xml = System.IO.File.ReadAllText(path);
            return Parse(xml);
        }

        private class DeferredPropertySet
        {
            public object Target { get; set; }
            public PropertyInfo Property { get; set; }
            public string ComponentName { get; set; }
        }

        /// <summary>
        /// Parse a single XML node into an Element and attach components found inside.
        /// Returned element is added to the provided world.Root list.
        /// </summary>
        private IWorldElement ParseElement(XmlNode node, Element world, IWorldElement? parent)
        {
            var name = GetAttr(node, "name");
            var description = GetAttr(node, "description");

            var element = new Element(name, description, parent);
            var uidText = GetAttr(node, "uid");
            if (!string.IsNullOrWhiteSpace(uidText) && Guid.TryParse(uidText, out var pinnedUid))
                element.Uid = pinnedUid;

            if (parent is Element parentElement)
                parentElement.AddChild(element);
            else
                world.AddChild(element);

            // Collect template overrides (everything except name/description/template)
            var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (node.Attributes != null)
            {
                foreach (XmlAttribute attr in node.Attributes)
                {
                    if (string.Equals(attr.Name, "name", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(attr.Name, "description", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(attr.Name, "template", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(attr.Name, "uid", StringComparison.OrdinalIgnoreCase))
                        continue;
                    overrides[attr.Name] = attr.Value;
                }
            }

            // If this element has a template, expand it first
            string templateName = GetAttr(node, "template");
            if (!string.IsNullOrEmpty(templateName) && TemplateProvider != null)
            {
                ExpandTemplate(templateName, overrides, element, world);
            }

            var deferredList = new List<DeferredPropertySet>();
            // The element owns its pose. Read the SDK <LocalTransform> block and
            // accept legacy TransformComponent nodes as transform data only, never
            // as an attached component.
            var explicitTransform = ReadLocalTransform(node);

            // Process component child nodes and nested elements
            foreach (XmlNode child in node.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element) continue;

                var childName = child.Name;

                // <LocalTransform> is a value block, never an element.
                if (string.Equals(childName, "LocalTransform", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(childName, "Transform", StringComparison.OrdinalIgnoreCase))
                    continue;

                // <Instance template="name" /> — inline template expansion
                if (string.Equals(childName, "Instance", StringComparison.OrdinalIgnoreCase))
                {
                    string instTmpl = GetAttr(child, "template");
                    if (!string.IsNullOrEmpty(instTmpl) && TemplateProvider != null)
                    {
                        var instOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (child.Attributes != null)
                        {
                            foreach (XmlAttribute attr in child.Attributes)
                            {
                                if (string.Equals(attr.Name, "template", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                instOverrides[attr.Name] = attr.Value;
                            }
                        }
                        ExpandTemplate(instTmpl, instOverrides, element, world);
                    }
                    continue;
                }

                if (IsTransformComponentNode(child))
                {
                    explicitTransform = ReadLegacyTransformComponent(child) ?? explicitTransform;
                    continue;
                }

                if (IsComponentNode(childName))
                {
                    var comp = CreateComponentFromNode(child, deferredList);
                    if (comp != null)
                        element.AddComponent(comp);
                    continue;
                }

                // Otherwise treat as nested element
                ParseElement(child, world, element);
            }

            ApplyLocalTransform(element, explicitTransform);

            // Resolve deferred properties for this element
            foreach (var ds in deferredList)
            {
                var refComp = element.Components.FirstOrDefault(c => string.Equals(c.Name, ds.ComponentName, StringComparison.OrdinalIgnoreCase));
                if (refComp != null && ds.Property.PropertyType.IsAssignableFrom(refComp.GetType()))
                {
                    ds.Property.SetValue(ds.Target, refComp);
                }
                else if (refComp == null)
                {
                    Console.WriteLine($"[WorldMLParser] WARNING: Could not find component named '{ds.ComponentName}' on element '{element.Name}' to satisfy property '{ds.Property.Name}'");
                }
            }

            return element;
        }

        /// <summary>True when the node is a component to attach rather than a nested
        /// element: the canonical <c>&lt;Component type="…" /&gt;</c>, the terse
        /// <c>&lt;TransformComponent … /&gt;</c> shorthand, or the old dialect's
        /// <c>&lt;Component&gt;&lt;Type&gt;MeshComponent&lt;/Type&gt;…</c> value
        /// block, whose component is named in a child element.</summary>
        private static bool IsComponentNode(string tag)
        {
            return tag.Equals("Component", StringComparison.OrdinalIgnoreCase)
                || tag.EndsWith("Component", StringComparison.OrdinalIgnoreCase);
        }

        private void ExpandTemplate(string templateName, Dictionary<string, string> overrides, Element parent, Element world)
        {
            var tmplDoc = TemplateProvider.GetTemplate(templateName);
            if (tmplDoc == null)
            {
                Console.WriteLine($"[WorldMLParser] WARNING: Template '{templateName}' not found.");
                return;
            }

            var tmplRoot = tmplDoc.DocumentElement;
            if (tmplRoot == null) return;

            foreach (XmlNode tmplChild in tmplRoot.ChildNodes)
            {
                if (tmplChild.NodeType != XmlNodeType.Element) continue;
                var clone = tmplChild.CloneNode(true);
                ApplyInterpolation(clone, overrides);
                // A template's uid belongs to the template definition, not to
                // each instance. Strip it so two instances never share a pin.
                StripUidAttributes(clone);
                ParseElement(clone, world, parent);
            }
        }

        private static void ApplyInterpolation(XmlNode node, Dictionary<string, string> overrides)
        {
            if (node.Attributes != null)
            {
                var attrsToUpdate = new List<(XmlAttribute, string)>();
                foreach (XmlAttribute attr in node.Attributes)
                {
                    var result = InterpolateString(attr.Value, overrides);
                    if (result != attr.Value)
                        attrsToUpdate.Add((attr, result));
                }
                foreach (var (attr, newVal) in attrsToUpdate)
                    attr.Value = newVal;
            }

            foreach (XmlNode child in node.ChildNodes)
            {
                if (child.NodeType == XmlNodeType.Element)
                    ApplyInterpolation(child, overrides);
                else if (child.NodeType == XmlNodeType.Text)
                {
                    var result = InterpolateString(child.Value, overrides);
                    if (result != child.Value)
                        child.Value = result;
                }
            }
        }

        private static string InterpolateString(string input, Dictionary<string, string> overrides)
        {
            if (string.IsNullOrEmpty(input) || !input.Contains("${"))
                return input;

            return _interpRegex.Replace(input, match =>
            {
                var name = match.Groups[1].Value;
                return overrides.TryGetValue(name, out var val) ? val : "0";
            });
        }

        /// <summary>
        /// Attempt to construct an IComponent instance from an XML node.
        /// Expected attributes: type (simple or full type name). Child nodes named Property can set properties.
        /// </summary>
        private IComponent? CreateComponentFromNode(XmlNode node, List<DeferredPropertySet> deferredList)
        {
            var typeName = GetAttr(node, "type") ?? GetAttr(node, "typename");
            if (string.IsNullOrWhiteSpace(typeName))
            {
                // Old dialect: the component is named in a <Type> child block.
                typeName = ChildElementValue(node, "Type");
            }
            if (string.IsNullOrWhiteSpace(typeName))
                typeName = node.LocalName ?? node.Name;
            if (string.IsNullOrWhiteSpace(typeName)) return null;

            // Live script types are resolved through the registry hook first:
            // after a hot reload both the old and new assemblies are still in
            // the AppDomain, and the old type must not win the scan.
            var compType = ComponentTypeResolver.Resolve(typeName);
            if (compType is null || !typeof(IComponent).IsAssignableFrom(compType))
            {
                var matches = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => !a.IsDynamic)
                    .SelectMany(a => SafeGetTypes(a))
                    .Where(t => typeof(IComponent).IsAssignableFrom(t) &&
                        (string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase)
                         || string.Equals(t.FullName, typeName, StringComparison.OrdinalIgnoreCase)
                         || t.GetCustomAttributes<ComponentAliasAttribute>()
                             .Any(a => string.Equals(a.Name, typeName, StringComparison.OrdinalIgnoreCase))))
                    .ToList();

                compType = matches.FirstOrDefault();

                // Short names collide (ButtonComponent lives in both
                // V12.Components and V12.Components.UI). Silent resolution used
                // to pick whichever assembly happened to load first, so say
                // which one won and how to disambiguate.
                if (matches.Count > 1 && MarkAmbiguousWarned(typeName))
                {
                    Console.WriteLine(
                        $"[WorldMLParser] WARNING: component type '{typeName}' is ambiguous; using " +
                        $"'{matches[0].FullName}'. Use a fully qualified type name to pick: " +
                        string.Join(", ", matches.Select(m => m.FullName)));
                }
            }

            if (compType == null)
            {
                // Silence here used to hide a whole dialect mismatch: every element
                // came back as a component-less shell with nothing on the console.
                Console.WriteLine($"[WorldMLParser] WARNING: Unknown component type '{typeName}' (element <{node.ParentNode?.Name}>) - component skipped. Is its assembly loaded?");
                return null;
            }

            object? instance = null;
            try { instance = Activator.CreateInstance(compType); } catch { return null; }

            // Activator returns object; verify it really implements IComponent before proceeding.
            if (instance is not IComponent component) return null;

            var uidText = GetAttr(node, "uid");
            if (!string.IsNullOrWhiteSpace(uidText) && Guid.TryParse(uidText, out var pinnedUid))
                component.Uid = pinnedUid;

            // Set simple properties from child <Property name="X" value="Y"/> or direct attributes on the component node
            // 1) attributes
            if (node.Attributes != null)
            {
                // Explicitly check for 'name' attribute to set component instance name
                var nameAttr = GetAttr(node, "name");
                if (nameAttr != null && component is ComponentBase cb)
                {
                    cb.Name = nameAttr;
                }

                foreach (XmlAttribute attr in node.Attributes)
                {
                    if (string.Equals(attr.Name, "type", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(attr.Name, "typename", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(attr.Name, "name", StringComparison.OrdinalIgnoreCase)) continue;
                    SetPropertyIfExists(instance, attr.Name, attr.Value, deferredList);
                }
            }

            // 2) child Property nodes, and the old dialect's direct child-element
            //    values (<Energy>1.2</Energy>, <Shape>Box</Shape>) alongside them.
            foreach (XmlNode child in node.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element) continue;

                if (string.Equals(child.LocalName, "Property", StringComparison.OrdinalIgnoreCase))
                {
                    var propName = GetAttr(child, "name");
                    var propValue = GetAttr(child, "value") ?? child.InnerText;
                    if (string.IsNullOrEmpty(propName)) continue;
                    SetPropertyIfExists(instance, propName, propValue, deferredList);
                    continue;
                }

                // <Type> already named the component; skip it here.
                if (string.Equals(child.LocalName, "Type", StringComparison.OrdinalIgnoreCase)) continue;

                // Only capture leaves; a nested block (e.g. <Position>) is not a value.
                var text = child.InnerText;
                if (string.IsNullOrWhiteSpace(text)) continue;
                bool hasElementChild = false;
                foreach (XmlNode gc in child.ChildNodes)
                    if (gc.NodeType == XmlNodeType.Element) { hasElementChild = true; break; }
                if (hasElementChild) continue;

                SetPropertyIfExists(instance, child.LocalName, text.Trim(), deferredList);
            }

            // 2b) Complex representable properties via <PropName><Value X="..." Y="..." Z="..." /></PropName>
            TryApplyComplexValues(instance, node);

            // 2c) List properties. Scalars cover List<string> via a comma-separated
            // attribute; child blocks cover object lists and nested lists.
            TryApplyListValues(instance, node, deferredList);

            // 2d) Reference hints (must run after the ref attribute itself).
            ApplyReferenceHints(instance, node);

            // 3) If the component has an SvgContent string property, capture
            //    the raw inner XML of this node (e.g. embedded <svg> element).
            if (component is V12.Components.SvgComponent svgComp && node.HasChildNodes)
            {
                var inner = node.InnerXml?.Trim();
                if (!string.IsNullOrEmpty(inner))
                    svgComp.SvgContent = inner;
            }

            // 4) For MeshComponent (Shape=Custom), collect <vert> and <tri> child elements
            if (component is V12.Components.MeshComponent meshComp && node.HasChildNodes)
            {
                var verts = new List<double>();
                var tris = new List<uint>();
                uint vertIndex = 0;
                foreach (XmlNode child in node.ChildNodes)
                {
                    if (child.NodeType != XmlNodeType.Element) continue;
                    if (string.Equals(child.Name, "vert", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(child.Name, "v", StringComparison.OrdinalIgnoreCase))
                    {
                        var x = TryParseDouble(child.Attributes?["x"]?.Value);
                        var y = TryParseDouble(child.Attributes?["y"]?.Value);
                        var z = TryParseDouble(child.Attributes?["z"]?.Value);
                        if (x.HasValue && y.HasValue && z.HasValue)
                        {
                            verts.Add(x.Value);
                            verts.Add(y.Value);
                            verts.Add(z.Value);
                            vertIndex++;
                        }
                    }
                    else if (string.Equals(child.Name, "tri", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(child.Name, "i", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(child.Name, "index", StringComparison.OrdinalIgnoreCase))
                    {
                        var aAttr = child.Attributes?["a"]?.Value ?? child.Attributes?["v1"]?.Value;
                        var bAttr = child.Attributes?["b"]?.Value ?? child.Attributes?["v2"]?.Value;
                        var cAttr = child.Attributes?["c"]?.Value ?? child.Attributes?["v3"]?.Value;
                        if (uint.TryParse(aAttr, out var a) &&
                            uint.TryParse(bAttr, out var b) &&
                            uint.TryParse(cAttr, out var c))
                        {
                            tris.Add(a); tris.Add(b); tris.Add(c);
                        }
                    }
                }
                if (verts.Count > 0)
                {
                    meshComp.CustomMeshPoints = verts.ToArray();
                    meshComp.Shape = V12.Components.MeshShape.Custom;
                }
                if (tris.Count > 0)
                    meshComp.CustomIndices = tris.ToArray();
            }

            return component;
        }

        private void SetPropertyIfExists(object target, string propName, string? value, List<DeferredPropertySet> deferredList)
        {
            if (value == null) return;
            var pi = target.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (pi != null && pi.CanWrite)
            {
                try
                {
                    if (pi.PropertyType == typeof(V12.Core.References.ElementRef))
                    {
                        pi.SetValue(target, new V12.Core.References.ElementRef(value));
                        return;
                    }

                    if (pi.PropertyType == typeof(V12.Core.References.ComponentRef))
                    {
                        pi.SetValue(target, new V12.Core.References.ComponentRef(value));
                        return;
                    }

                    // Defer if property type is a component/interface and value is a string
                    if ((pi.PropertyType.IsInterface || typeof(IComponent).IsAssignableFrom(pi.PropertyType)) && pi.PropertyType != typeof(string))
                    {
                        deferredList.Add(new DeferredPropertySet { Target = target, Property = pi, ComponentName = value });
                        return;
                    }

                    // List<string> from one attribute: Tabs="Controls,Data,About".
                    if (GetListElementType(pi.PropertyType) == typeof(string))
                    {
                        if (pi.GetValue(target) is not System.Collections.IList textList)
                        {
                            if (Activator.CreateInstance(pi.PropertyType) is not System.Collections.IList created) return;
                            textList = created;
                        }

                        textList.Clear();
                        foreach (var part in SplitList(value)) textList.Add(part);
                        pi.SetValue(target, textList);
                        return;
                    }

                    var converted = ConvertToType(value, pi.PropertyType);
                    pi.SetValue(target, converted);
                    //Console.WriteLine($"[WorldMLParser] Set {propName} to {value} on {target.GetType().Name}");
                    return;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[WorldMLParser] Error setting {propName}: {ex.Message}");
                    return;
                }
            }

            var fi = target.GetType().GetField(propName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (fi == null) return;
            try
            {
                if ((fi.FieldType.IsInterface || typeof(IComponent).IsAssignableFrom(fi.FieldType)) && fi.FieldType != typeof(string))
                {
                    var param = new DeferredPropertySet { Target = target };
                    // Property required by DeferredPropertySet - build a helper isn't necessary
                    // just skip; fields to component references are rare
                    return;
                }
                var converted = ConvertToType(value, fi.FieldType);
                fi.SetValue(target, converted);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WorldMLParser] Error setting {propName}: {ex.Message}");
            }
        }

        /// <summary>
        /// Applies "PropertyHint" attributes to ref properties after the ref
        /// itself has been set. Hints are advisory fingerprints used only to
        /// rank relink suggestions.
        /// </summary>
        private static void ApplyReferenceHints(object instance, XmlNode node)
        {
            if (node.Attributes == null) return;

            foreach (XmlAttribute attr in node.Attributes)
            {
                if (!attr.Name.EndsWith("Hint", StringComparison.OrdinalIgnoreCase)) continue;

                var propName = attr.Name[..^"Hint".Length];
                var prop = instance.GetType().GetProperty(propName,
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop == null || !prop.CanRead) continue;

                var value = prop.GetValue(instance);
                if (value is V12.Core.References.ElementRef elementRef)
                    elementRef.Hint = attr.Value;
                else if (value is V12.Core.References.ComponentRef componentRef)
                    componentRef.Hint = attr.Value;
            }
        }

        /// <summary>Removes uid attributes from a cloned template subtree.</summary>
        private static void StripUidAttributes(XmlNode node)
        {
            node.Attributes?.RemoveNamedItem("uid");
            foreach (XmlNode child in node.ChildNodes)
                if (child.NodeType == XmlNodeType.Element)
                    StripUidAttributes(child);
        }

        private static Type? GetListElementType(Type type)
        {
            if (!type.IsGenericType) return null;
            return type.GetGenericTypeDefinition() == typeof(List<>)
                ? type.GetGenericArguments()[0]
                : null;
        }

        private static IEnumerable<string> SplitList(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) yield break;
            foreach (var part in text.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = part.Trim();
                if (trimmed.Length > 0) yield return trimmed;
            }
        }

        /// <summary>
        /// Fills <c>List&lt;T&gt;</c> properties from child blocks, so widgets whose
        /// data is a list can be authored in WorldML:
        ///
        /// <code>
        /// &lt;Component type="V12.Components.UI.TableComponent"&gt;
        ///   &lt;Columns&gt;
        ///     &lt;Item Header="Signal" Flex="2" /&gt;
        ///     &lt;Item Header="Live" Flex="1" /&gt;
        ///   &lt;/Columns&gt;
        ///   &lt;Rows&gt;
        ///     &lt;Item&gt;&lt;Cells&gt;&lt;Item&gt;Pulse&lt;/Item&gt;&lt;Item&gt;0&lt;/Item&gt;&lt;/Cells&gt;&lt;/Item&gt;
        ///   &lt;/Rows&gt;
        /// &lt;/Component&gt;
        /// </code>
        ///
        /// String lists also accept text or one attribute:
        /// <c>&lt;Items&gt;Amber, Bone&lt;/Items&gt;</c> or <c>Items="Amber,Bone"</c>.
        /// </summary>
        private void TryApplyListValues(object instance, XmlNode ownerNode, List<DeferredPropertySet> deferredList)
        {
            foreach (XmlNode block in ownerNode.ChildNodes)
            {
                if (block.NodeType != XmlNodeType.Element) continue;
                if (string.Equals(block.LocalName, "Property", StringComparison.OrdinalIgnoreCase)) continue;

                var prop = instance.GetType().GetProperty(
                    block.LocalName,
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop is null || !prop.CanWrite) continue;

                var elementType = GetListElementType(prop.PropertyType);
                if (elementType is null) continue;

                if (prop.GetValue(instance) is not System.Collections.IList list)
                {
                    if (Activator.CreateInstance(prop.PropertyType) is not System.Collections.IList created)
                        continue;
                    list = created;
                    prop.SetValue(instance, list);
                }

                list.Clear();

                bool hasElementChild = false;
                foreach (XmlNode grandchild in block.ChildNodes)
                    if (grandchild.NodeType == XmlNodeType.Element) { hasElementChild = true; break; }

                if (!hasElementChild)
                {
                    foreach (var entry in SplitList(block.InnerText))
                        AddListItem(list, elementType, entry);
                    continue;
                }

                foreach (XmlNode item in block.ChildNodes)
                {
                    if (item.NodeType != XmlNodeType.Element) continue;

                    if (elementType == typeof(string))
                    {
                        var value = item.InnerText.Trim();
                        if (value.Length > 0) list.Add(value);
                        continue;
                    }

                    object? entry = null;
                    try { entry = Activator.CreateInstance(elementType); } catch { }
                    if (entry is null) continue;

                    if (item.Attributes != null)
                        foreach (XmlAttribute attr in item.Attributes)
                            SetPropertyIfExists(entry, attr.Name, attr.Value, deferredList);

                    // Nested lists, e.g. a table row's <Cells>.
                    TryApplyListValues(entry, item, deferredList);
                    list.Add(entry);
                }
            }
        }

        private static void AddListItem(System.Collections.IList list, Type elementType, string value)
        {
            try
            {
                if (elementType == typeof(string)) { list.Add(value); return; }
                if (elementType.IsEnum) { list.Add(Enum.Parse(elementType, value, true)); return; }
                list.Add(Convert.ChangeType(value, elementType, CultureInfo.InvariantCulture));
            }
            catch
            {
                // A bad item is skipped; the rest of the list still loads.
            }
        }

        private object? ConvertToType(string value, Type targetType)
        {
            if (targetType == typeof(string)) return value;
            if (targetType.IsEnum)
            {
                try { return Enum.Parse(targetType, value, true); } catch { return null; }
            }
            try
            {
                if (Nullable.GetUnderlyingType(targetType) is Type ut)
                {
                    if (string.IsNullOrEmpty(value)) return null;
                    return Convert.ChangeType(value, ut);
                }
                return Convert.ChangeType(value, targetType);
            }
            catch { return null; }
        }

        private void TryApplyComplexValues(object instance, XmlNode compNode)
        {
            var props = instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
            foreach (var prop in props)
            {
                if (!prop.CanWrite) continue;
                if (prop.GetCustomAttribute<MongoDB.Bson.Serialization.Attributes.BsonIgnoreAttribute>() != null) continue;
                if (!IsRepresentableComplex(prop.PropertyType)) continue;

                // Find child element named after the property
                XmlNode propNode = null;
                foreach (XmlNode child in compNode.ChildNodes)
                {
                    if (child.NodeType != XmlNodeType.Element) continue;
                    if (string.Equals(child.LocalName ?? child.Name, prop.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        propNode = child;
                        break;
                    }
                }
                if (propNode == null) continue;

                XmlNode valueNode = null;
                foreach (XmlNode gc in propNode.ChildNodes)
                {
                    if (gc.NodeType == XmlNodeType.Element && string.Equals(gc.LocalName ?? gc.Name, "Value", StringComparison.OrdinalIgnoreCase))
                    {
                        valueNode = gc;
                        break;
                    }
                }
                if (valueNode == null)
                {
                    if (HasVectorAttributes(propNode))
                        valueNode = propNode;
                    else
                        continue;
                }

                var parsed = ParseValueNode(valueNode, prop.PropertyType);
                if (parsed != null)
                {
                    try { prop.SetValue(instance, parsed); } catch { }
                }
            }
        }

        private static bool HasVectorAttributes(XmlNode node)
        {
            if (node.Attributes == null) return false;
            foreach (XmlAttribute a in node.Attributes)
            {
                var n = a.Name;
                if (string.Equals(n, "X", StringComparison.OrdinalIgnoreCase) || string.Equals(n, "Y", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n, "Z", StringComparison.OrdinalIgnoreCase) || string.Equals(n, "W", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n, "R", StringComparison.OrdinalIgnoreCase) || string.Equals(n, "G", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n, "B", StringComparison.OrdinalIgnoreCase) || string.Equals(n, "A", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool IsRepresentableComplex(Type t)
        {
            var ut = Nullable.GetUnderlyingType(t) ?? t;
            if (ut == typeof(Vector2) || ut == typeof(Vector3) || ut == typeof(Vector4) || ut == typeof(Quaternion) || ut == typeof(Color))
                return true;
            var fn = ut.FullName ?? "";
            if (fn.StartsWith("Prowl.Vector.", StringComparison.Ordinal))
            {
                if (fn.Contains("Float2") || fn.Contains("Float3") || fn.Contains("Float4") || fn.Contains("Double2") || fn.Contains("Double3") || fn.Contains("Double4") || fn.Contains("Int2") || fn.Contains("Int3") || fn.Contains("Int4") || fn.Contains("Color"))
                    return true;
            }
            return false;
        }

        private static object ParseValueNode(XmlNode valueNode, Type targetType)
        {
            var ut = Nullable.GetUnderlyingType(targetType) ?? targetType;
            string GetValueAttr(string name) => GetAttr(valueNode, name) ?? "";
            bool TryFloat(string name, out float v) => float.TryParse(GetValueAttr(name), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
            bool TryInt(string name, out int v) => int.TryParse(GetValueAttr(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out v);

            if (ut == typeof(Vector2))
            {
                if (TryFloat("X", out var x) && TryFloat("Y", out var y)) return new Vector2(x, y);
            }
            else if (ut == typeof(Vector3))
            {
                if (TryFloat("X", out var x) && TryFloat("Y", out var y) && TryFloat("Z", out var z)) return new Vector3(x, y, z);
            }
            else if (ut == typeof(Vector4))
            {
                if (TryFloat("X", out var x) && TryFloat("Y", out var y) && TryFloat("Z", out var z) && TryFloat("W", out var w)) return new Vector4(x, y, z, w);
            }
            else if (ut == typeof(Quaternion))
            {
                if (TryFloat("X", out var x) && TryFloat("Y", out var y) && TryFloat("Z", out var z) && TryFloat("W", out var w)) return new Quaternion(x, y, z, w);
            }
            else if (ut == typeof(Color))
            {
                // Accept both 0-255 bytes and 0-1 floats
                bool hasR = TryFloat("R", out var rf);
                bool hasG = TryFloat("G", out var gf);
                bool hasB = TryFloat("B", out var bf);
                bool hasA = TryFloat("A", out var af);
                if (hasR && hasG && hasB)
                {
                    int R = rf <= 1 && rf >= 0 && GetValueAttr("R").Contains(".") ? (int)(rf * 255) : (int)rf;
                    int G = gf <= 1 && gf >= 0 && GetValueAttr("G").Contains(".") ? (int)(gf * 255) : (int)gf;
                    int B = bf <= 1 && bf >= 0 && GetValueAttr("B").Contains(".") ? (int)(bf * 255) : (int)bf;
                    int A = hasA ? (af <= 1 && af >= 0 && GetValueAttr("A").Contains(".") ? (int)(af * 255) : (int)af) : 255;
                    R = Math.Clamp(R, 0, 255); G = Math.Clamp(G, 0, 255); B = Math.Clamp(B, 0, 255); A = Math.Clamp(A, 0, 255);
                    return Color.FromArgb(A, R, G, B);
                }
            }
            else if (ut.FullName?.StartsWith("Prowl.Vector.", StringComparison.Ordinal) == true)
            {
                try
                {
                    var instance = Activator.CreateInstance(ut);
                    bool any = false;
                    foreach (var p in ut.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (!p.CanWrite) continue;
                        var attrVal = GetValueAttr(p.Name);
                        if (string.IsNullOrEmpty(attrVal)) continue;
                        object conv = null;
                        if (p.PropertyType == typeof(float) && float.TryParse(attrVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var fv)) conv = fv;
                        else if (p.PropertyType == typeof(double) && double.TryParse(attrVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var dv)) conv = dv;
                        else if (p.PropertyType == typeof(int) && int.TryParse(attrVal, out var iv)) conv = iv;
                        else if (p.PropertyType == typeof(byte) && byte.TryParse(attrVal, out var bv)) conv = bv;
                        else continue;
                        p.SetValue(instance, conv);
                        any = true;
                    }
                    // Also try fields
                    foreach (var f in ut.GetFields(BindingFlags.Public | BindingFlags.Instance))
                    {
                        var attrVal = GetValueAttr(f.Name);
                        if (string.IsNullOrEmpty(attrVal)) continue;
                        object conv = null;
                        if (f.FieldType == typeof(float) && float.TryParse(attrVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var fv)) conv = fv;
                        else if (f.FieldType == typeof(double) && double.TryParse(attrVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var dv)) conv = dv;
                        else if (f.FieldType == typeof(int) && int.TryParse(attrVal, out var iv)) conv = iv;
                        else if (f.FieldType == typeof(byte) && byte.TryParse(attrVal, out var bv)) conv = bv;
                        else continue;
                        f.SetValue(instance, conv);
                        any = true;
                    }
                    if (any) return instance;
                }
                catch { }
            }
            return null;
        }

        private IEnumerable<Type> SafeGetTypes(Assembly a)
        {
            try { return a.GetTypes(); } catch { return Array.Empty<Type>(); }
        }

        /// <summary>Case-insensitive attribute lookup. .NET's XmlDocument indexer
        /// is case-sensitive, so <c>Attributes["name"]</c> silently returns null for
        /// an SDK-style <c>Name="…"</c> — which used to drop every element name and
        /// every component type in that dialect without a warning.</summary>
        private static string? GetAttr(XmlNode node, string name)
        {
            if (node.Attributes == null) return null;
            foreach (XmlAttribute attr in node.Attributes)
                if (string.Equals(attr.Name, name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(attr.LocalName, name, StringComparison.OrdinalIgnoreCase))
                    return attr.Value;
            return null;
        }

        /// <summary>Value of a direct child element named <paramref name="name"/>.</summary>
        private static string? ChildElementValue(XmlNode node, string name)
        {
            foreach (XmlNode child in node.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element) continue;
                if (string.Equals(child.LocalName ?? child.Name, name, StringComparison.OrdinalIgnoreCase))
                    return child.InnerText?.Trim();
            }
            return null;
        }

        /// <summary>Read the SDK dialect's <c>&lt;LocalTransform&gt;</c> value block
        /// (<c>&lt;Position&gt;0,2.6,7&lt;/Position&gt;</c> etc.).</summary>
        private static TRS? ReadLocalTransform(XmlNode node)
        {
            XmlNode? block = null;
            foreach (XmlNode child in node.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element) continue;
                var n = child.LocalName ?? child.Name;
                if (string.Equals(n, "LocalTransform", StringComparison.OrdinalIgnoreCase))
                {
                    block = child;
                    break;
                }
            }
            if (block == null) return null;

            var trs = new TRS { Position = Vector3.Zero, Rotation = Quaternion.Identity, Scale = Vector3.One };
            foreach (XmlNode field in block.ChildNodes)
            {
                if (field.NodeType != XmlNodeType.Element) continue;
                var fname = field.LocalName ?? field.Name;
                var raw = field.InnerText?.Trim();
                if (string.IsNullOrEmpty(raw)) continue;

                if (string.Equals(fname, "Position", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseVector3(raw, out var p)) trs.Position = p;
                }
                else if (string.Equals(fname, "Scale", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseVector3(raw, out var s)) trs.Scale = s;
                }
                else if (string.Equals(fname, "Rotation", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseRotation(raw, out var q)) trs.Rotation = q;
                }
            }
            return trs;
        }

        /// <summary>Apply the parsed pose to the element. Both the SDK
        /// <c>&lt;LocalTransform&gt;</c> block and legacy TransformComponent
        /// attributes land here; the element owns the only copy.</summary>
        private static void ApplyLocalTransform(Element element, TRS? explicitTransform)
        {
            if (explicitTransform == null) return;
            element.LocalTransform = explicitTransform.Value;
        }

        private static bool IsTransformComponentNode(XmlNode node)
        {
            if (string.Equals(node.Name, "TransformComponent", StringComparison.OrdinalIgnoreCase))
                return true;

            var type = GetAttr(node, "type")
                ?? GetAttr(node, "Type")
                ?? ChildElementValue(node, "Type");
            return string.Equals(type, "TransformComponent", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Read a legacy TransformComponent node as a pose. Axis names
        /// match the old component: X/Y/Z position, rotationX pitch, rotationY
        /// yaw, rotationZ roll, all in degrees. The node is never attached.</summary>
        private static TRS? ReadLegacyTransformComponent(XmlNode node)
        {
            float Read(string name, float fallback = 0f)
            {
                var raw = GetAttr(node, name) ?? ChildElementValue(node, name);
                return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : fallback;
            }

            bool Has(string name)
                => GetAttr(node, name) != null || ChildElementValue(node, name) != null;

            if (!Has("x") && !Has("y") && !Has("z")
                && !Has("rotation") && !Has("rotationX") && !Has("rotationY") && !Has("rotationZ"))
                return null;

            const float deg2rad = MathF.PI / 180f;
            float yaw = Has("rotationY") ? Read("rotationY") : Read("rotation");
            float pitch = Read("rotationX");
            float roll = Read("rotationZ");

            return new TRS
            {
                Position = new Vector3(Read("x"), Read("y"), Read("z")),
                Rotation = Quaternion.CreateFromYawPitchRoll(yaw * deg2rad, pitch * deg2rad, roll * deg2rad),
                Scale = Vector3.One
            };
        }

        private static bool TryParseVector3(string raw, out Vector3 value)
        {
            value = Vector3.Zero;
            var parts = SplitComponents(raw);
            if (parts.Length != 3) return false;
            value = new Vector3(parts[0], parts[1], parts[2]);
            return true;
        }

        /// <summary>Accepts either <c>x,y,z</c> or <c>(x, y, z)</c>.</summary>
        private static float[] SplitComponents(string raw)
        {
            var cleaned = raw.Trim().Trim('(', ')', '[', ']');
            var parts = cleaned.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var result = new float[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out result[i]))
                    return Array.Empty<float>();
            }
            return result;
        }

        /// <summary>Rotation accepts either the author-friendly three-value
        /// Euler form (<c>x,y,z</c> degrees: pitch, yaw, roll) or the legacy
        /// four-value quaternion form (<c>x,y,z,w</c>). A degenerate all-zero
        /// quaternion is read as identity.</summary>
        private static bool TryParseRotation(string raw, out Quaternion value)
        {
            value = Quaternion.Identity;
            var parts = SplitComponents(raw);

            if (parts.Length == 3)
            {
                const float deg2rad = MathF.PI / 180f;
                value = Quaternion.CreateFromYawPitchRoll(
                    yaw: parts[1] * deg2rad,
                    pitch: parts[0] * deg2rad,
                    roll: parts[2] * deg2rad);
                return true;
            }

            if (parts.Length != 4) return false;
            if (parts[0] == 0 && parts[1] == 0 && parts[2] == 0 && parts[3] == 0) return true;
            value = Quaternion.Normalize(new Quaternion(parts[0], parts[1], parts[2], parts[3]));
            return true;
        }

        private static double? TryParseDouble(string? value)
        {
            if (value == null) return null;
            if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var result))
                return result;
            return null;
        }
    }
}
