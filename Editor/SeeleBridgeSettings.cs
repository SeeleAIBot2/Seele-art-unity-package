using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Seele.DccBridge.Editor
{
    internal static class SeeleBridgeSettings
    {
        internal const string ProductionWorkspaceOrigin = "https://www.seeles.ai";
        private const string AdditionalAllowedOriginsKey = "ai.seele.dcc-bridge.additional-allowed-origins";
        private const string LegacyApiBaseKey = "ai.seele.dcc-bridge.legacy-api-base";

        internal static string AdditionalAllowedOrigins
        {
            get => EditorPrefs.GetString(AdditionalAllowedOriginsKey, string.Empty);
            set => EditorPrefs.SetString(AdditionalAllowedOriginsKey, value ?? string.Empty);
        }

        internal static string LegacyApiBase
        {
            get => EditorPrefs.GetString(LegacyApiBaseKey, string.Empty);
            set => EditorPrefs.SetString(LegacyApiBaseKey, value ?? string.Empty);
        }

        internal static IEnumerable<string> GetAdditionalAllowedOrigins()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var values = AdditionalAllowedOrigins.Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var value in values)
            {
                if (TryNormalizeOrigin(value, out var normalized) && seen.Add(normalized))
                    yield return normalized;
            }
        }

        internal static bool TryNormalizeOrigin(string value, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrWhiteSpace(value) || value.IndexOf('*') >= 0) return false;
            if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
                !string.IsNullOrEmpty(uri.Fragment) || uri.AbsolutePath != "/" || string.IsNullOrEmpty(uri.Host))
                return false;
            if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
                return false;

            normalized = uri.GetLeftPart(UriPartial.Authority);
            return true;
        }

        internal static string NormalizeApiBase(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException("Legacy API base is not configured. Configure it explicitly in Project Settings > Seele Bridge.");
            if (!TryNormalizeOrigin(value, out var normalized))
                throw new InvalidOperationException("API base must be an HTTPS origin, or a loopback HTTP origin for local development.");
            return normalized;
        }
    }

    internal sealed class SeeleBridgeSettingsProvider : SettingsProvider
    {
        private string additionalAllowedOrigins;
        private string legacyApiBase;

        private SeeleBridgeSettingsProvider(string path, SettingsScope scope) : base(path, scope) { }

        [SettingsProvider]
        public static SettingsProvider CreateProvider()
        {
            return new SeeleBridgeSettingsProvider("Project/Seele Bridge", SettingsScope.Project)
            {
                keywords = new HashSet<string>(new[] { "Seele", "Bridge", "Origin", "API" }),
            };
        }

        public override void OnActivate(string searchContext, UnityEngine.UIElements.VisualElement rootElement)
        {
            additionalAllowedOrigins = SeeleBridgeSettings.AdditionalAllowedOrigins;
            legacyApiBase = SeeleBridgeSettings.LegacyApiBase;
        }

        public override void OnGUI(string searchContext)
        {
            EditorGUILayout.HelpBox(
                "These settings are stored in EditorPrefs on this machine and are not committed with the Unity project.",
                MessageType.Info);

            EditorGUILayout.LabelField("Additional Allowed Workspace Origins", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "One exact origin per line. HTTPS is required except for loopback HTTP development origins. Wildcards, paths, query strings, and credentials are rejected.",
                MessageType.None);
            additionalAllowedOrigins = EditorGUILayout.TextArea(additionalAllowedOrigins ?? string.Empty, GUILayout.MinHeight(70));

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Optional Legacy API Base", EditorStyles.boldLabel);
            legacyApiBase = EditorGUILayout.TextField(legacyApiBase ?? string.Empty);
            EditorGUILayout.HelpBox(
                "The Workspace-to-Unity local bridge does not use this value. Legacy API clients fail closed until a valid base is explicitly configured. Do not store access tokens here.",
                MessageType.None);

            if (GUILayout.Button("Save Local Settings"))
            {
                ValidateOrigins(additionalAllowedOrigins);
                if (!string.IsNullOrWhiteSpace(legacyApiBase))
                    legacyApiBase = SeeleBridgeSettings.NormalizeApiBase(legacyApiBase);
                SeeleBridgeSettings.AdditionalAllowedOrigins = additionalAllowedOrigins;
                SeeleBridgeSettings.LegacyApiBase = legacyApiBase;
            }
        }

        private static void ValidateOrigins(string values)
        {
            foreach (var value in (values ?? string.Empty).Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!SeeleBridgeSettings.TryNormalizeOrigin(value, out _))
                    throw new InvalidOperationException("Invalid allowed origin: " + value.Trim());
            }
        }
    }
}
