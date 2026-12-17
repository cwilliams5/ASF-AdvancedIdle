using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdvancedIdle.Tests;

/// <summary>
///     INCIDENT (2026-12-16, first launch on ASF 7.0.0.12 win-x64): ASF's MEF host reads the
///     custom attributes of EVERY method on the exported plugin class while composing it
///     (System.Composition OnImportsSatisfiedFeature). A Debug build stamps
///     [DebuggerStepThrough] on async methods; the trimmed .NET 11 host no longer ships that
///     type, so composition threw TypeLoadException and ASF exited with code 1, taking every
///     bot down with it. The exported class must carry only attributes that resolve on a
///     trimmed host, in every build configuration: keep it free of compiler-generated ones
///     (no async/iterator methods - delegate to a helper and return its Task).
/// </summary>
#pragma warning disable CA1812 // instantiated by MSTest via [assembly: DiscoverInternals]
[TestClass]
internal sealed class PluginLoadSurfaceTests {
	private static readonly HashSet<string> AllowedAttributeNamespaces = new(StringComparer.Ordinal) {
		"System.Composition",
		"JetBrains.Annotations"
	};

	private static readonly HashSet<string> AllowedAttributeTypes = new(StringComparer.Ordinal) {
		"System.Runtime.CompilerServices.NullableAttribute",
		"System.Runtime.CompilerServices.NullableContextAttribute"
	};

	[TestMethod]
	public void ExportedPluginClassCarriesOnlyTrimSafeAttributes() {
		Type plugin = typeof(AdvancedIdlePlugin);
		const BindingFlags everyDeclaredMember = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

		IEnumerable<(string Owner, CustomAttributeData Attribute)> attributes = plugin.GetCustomAttributesData().Select(attribute => (plugin.Name, attribute))
			// Methods (OnImportsSatisfied scan), constructors (ImportingConstructor), properties
			// (property imports), fields for good measure. Nested types are excluded: compiler
			// closures live there and MEF never composes them.
			.Concat(plugin.GetMembers(everyDeclaredMember).Where(static member => member.MemberType is MemberTypes.Method or MemberTypes.Constructor or MemberTypes.Property or MemberTypes.Field).SelectMany(static member => member.GetCustomAttributesData().Select(attribute => (member.Name, attribute))));

		string[] offenders = attributes
			.Where(static entry => !AllowedAttributeTypes.Contains(entry.Attribute.AttributeType.FullName ?? "") && !AllowedAttributeNamespaces.Contains(entry.Attribute.AttributeType.Namespace ?? ""))
			.Select(static entry => $"{entry.Owner}: [{entry.Attribute.AttributeType.FullName}]")
			.ToArray();

		Assert.IsEmpty(offenders, "Attributes on the MEF-scanned plugin class that a trimmed ASF host may not resolve (make the method non-async, delegate to a helper):\n" + string.Join("\n", offenders));
	}
}
#pragma warning restore CA1812
