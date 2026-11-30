// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;

namespace Microsoft.NET.ProjectData;

/// <summary>
/// Drops the SDK's off-by-default interceptor generators from framework/SDK pack analyzer
/// expansion unless their interceptor namespace is enabled for the compilation.
/// </summary>
internal static class InterceptorGeneratorFilter
{
	private const string InterceptorsNamespacesFeature = "InterceptorsNamespaces";

	private static readonly (string FileName, string[] Namespace)[] Generators =
	[
		("Microsoft.AspNetCore.Http.RequestDelegateGenerator.dll", ["Microsoft", "AspNetCore", "Http", "Generated"]),
		("Microsoft.Extensions.Configuration.Binder.SourceGeneration.dll", ["Microsoft", "Extensions", "Configuration", "Binder", "SourceGeneration"]),
	];

	public static ImmutableArray<string> Filter(ImmutableArray<string> packAnalyzerRefs, IReadOnlyList<string> commandLineArguments)
	{
		if (packAnalyzerRefs.IsDefaultOrEmpty)
		{
			return packAnalyzerRefs;
		}

		string[]? enabledNamespaces = null;
		ImmutableArray<string>.Builder? result = null;
		for (int i = 0; i < packAnalyzerRefs.Length; i++)
		{
			string analyzerPath = packAnalyzerRefs[i];
			if (IsDisabledGenerator(analyzerPath, commandLineArguments, ref enabledNamespaces))
			{
				if (result is null)
				{
					result = ImmutableArray.CreateBuilder<string>(packAnalyzerRefs.Length - 1);
					for (int j = 0; j < i; j++)
					{
						result.Add(packAnalyzerRefs[j]);
					}
				}

				System.Diagnostics.Trace.TraceInformation(
					"[lscache] Skipping legacy analyzer {0} because its interceptor namespace is not enabled.",
					analyzerPath);
			}
			else
			{
				result?.Add(analyzerPath);
			}
		}

		return result?.ToImmutable() ?? packAnalyzerRefs;
	}

	private static bool IsDisabledGenerator(string analyzerPath, IReadOnlyList<string> commandLineArguments, ref string[]? enabledNamespaces)
	{
		string fileName = Path.GetFileName(analyzerPath);
		foreach ((string generatorFileName, string[] generatorNamespace) in Generators)
		{
			if (string.Equals(fileName, generatorFileName, StringComparison.OrdinalIgnoreCase))
			{
				enabledNamespaces ??= GetInterceptorsNamespaces(commandLineArguments);
				return !IsNamespaceEnabled(generatorNamespace, enabledNamespaces);
			}
		}

		return false;
	}

	/// <summary>
	/// Mirrors <c>CSharpCommandLineParser</c> <c>/features</c> handling: a bare <c>/features</c>
	/// clears earlier features, values are unquoted and comma-split, and the last
	/// <c>InterceptorsNamespaces=</c> entry wins.
	/// </summary>
	private static string[] GetInterceptorsNamespaces(IReadOnlyList<string> commandLineArguments)
	{
		string? namespaces = null;
		foreach (string arg in commandLineArguments)
		{
			if (!TryGetFeaturesValue(arg, out string? value))
			{
				continue;
			}

			if (value is null)
			{
				namespaces = null;
				continue;
			}

			foreach (string feature in Unquote(value).Split(',', StringSplitOptions.RemoveEmptyEntries))
			{
				int equals = feature.IndexOf('=');
				if (equals > 0 && string.Equals(feature[..equals], InterceptorsNamespacesFeature, StringComparison.Ordinal))
				{
					namespaces = feature[(equals + 1)..].Trim('"');
				}
				else if (equals < 0 && string.Equals(feature, InterceptorsNamespacesFeature, StringComparison.Ordinal))
				{
					namespaces = "true";
				}
			}
		}

		return string.IsNullOrEmpty(namespaces) ? [] : namespaces.Split(';');
	}

	private static bool TryGetFeaturesValue(string arg, out string? value)
	{
		value = null;
		if (arg.Length < 2 || (arg[0] != '/' && arg[0] != '-'))
		{
			return false;
		}

		int colon = arg.IndexOf(':', 1);
		string name = colon < 0 ? arg[1..] : arg[1..colon];
		if (!string.Equals(name, "features", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		if (colon >= 0)
		{
			value = arg[(colon + 1)..];
		}

		return true;
	}

	private static string Unquote(string value)
		=> value.Length > 1 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;

	/// <summary>
	/// Mirrors the compiler's interceptor namespace check: an enabled namespace matches when
	/// it is <c>global</c> or a segment-wise ordinal prefix of the interceptor's namespace.
	/// </summary>
	private static bool IsNamespaceEnabled(string[] generatorNamespace, string[] enabledNamespaces)
	{
		foreach (string enabledNamespace in enabledNamespaces)
		{
			string[] segments = enabledNamespace.Split('.');
			if (segments is ["global"])
			{
				return true;
			}

			if (segments.Length > generatorNamespace.Length)
			{
				continue;
			}

			bool matches = true;
			for (int i = 0; i < segments.Length; i++)
			{
				if (!string.Equals(segments[i], generatorNamespace[i], StringComparison.Ordinal))
				{
					matches = false;
					break;
				}
			}

			if (matches)
			{
				return true;
			}
		}

		return false;
	}
}
