#if UNITY_EDITOR
using System.Text;
using Nox.CCK.Utils;
using Nox.Sessions.V8.Runtime;
using Nox.V8.Runtime;
using UnityEditor;
using UnityEngine;

namespace Nox.Sessions.V8.Editor {
	[CustomEditor(typeof(V8BackingSession))]
	public class V8BackingSessionEditor : UnityEditor.Editor {
		private const double REFRESH_INTERVAL = 0.05;

		private double _nextRefresh;

		private void OnEnable()
			=> EditorApplication.update += OnUpdate;

		private void OnDisable()
			=> EditorApplication.update -= OnUpdate;

		private void OnUpdate() {
			if (!Application.isPlaying || EditorApplication.timeSinceStartup < _nextRefresh)
				return;

			_nextRefresh = EditorApplication.timeSinceStartup + REFRESH_INTERVAL;
			Repaint();
		}

		public override void OnInspectorGUI() {
			DrawDefaultInspector();

			var backing = (V8BackingSession)target;
			var isolate = backing.Isolate;
			if (isolate == null) {
				EditorGUILayout.HelpBox("No isolate: the script is not started.", MessageType.Info);
				return;
			}

			var text = Build(backing);
			var rows = 1;
			foreach (var c in text)
				if (c == '\n')
					rows++;

			EditorGUILayout.Space();
			EditorGUILayout.LabelField("Isolate", EditorStyles.boldLabel);
			EditorGUILayout.SelectableLabel(
				text,
				EditorStyles.textArea,
				GUILayout.Height(EditorGUIUtility.singleLineHeight * (rows + 1))
			);

			using (new EditorGUILayout.HorizontalScope()) {
				if (GUILayout.Button("Log to console"))
					UnityEngine.Debug.Log(text);
				if (GUILayout.Button("Copy"))
					EditorGUIUtility.systemCopyBuffer = text;
			}
		}

		private static string Build(V8BackingSession backing) {
			var isolate = backing.Isolate;
			var p       = isolate.Profile;
			var text    = new StringBuilder(720);

			text.Append("initialized=").Append(backing.Initialized)
				.Append(" isolate=").Append(isolate.Name)
				.Append(" tags=").Append(backing.Tags == null ? "(none)" : string.Join(",", backing.Tags)).AppendLine();

			text.Append("state=").Append(p.State)
				.Append(" jitless=").Append(p.IsJitless)
				.Append(" uptime=").Append(p.Uptime.TotalSeconds.ToString("F1")).Append("s")
				.Append(" cpu=").Append(p.CpuTime.TotalMilliseconds.ToString("F0")).Append("ms")
				.Append(" (").Append(p.CpuUsagePercent.ToString("F1")).Append("%)").AppendLine();

			text.Append("heap used=").Append(Units.FormatBytes(p.HeapUsedBytes))
				.Append(" total=").Append(Units.FormatBytes(p.HeapTotalBytes))
				.Append(" limit=").Append(Units.FormatBytes(p.HeapLimitBytes))
				.Append(" physical=").Append(Units.FormatBytes(p.HeapPhysicalBytes)).AppendLine();

			text.Append("memory=").Append(Units.FormatBytes(p.MemoryBytes))
				.Append(" external=").Append(Units.FormatBytes(p.ExternalMemoryBytes))
				.Append(" malloced=").Append(Units.FormatBytes(p.MallocedBytes))
				.Append(" peak=").Append(Units.FormatBytes(p.PeakMallocedBytes))
				.Append(" contexts=").Append(p.NativeContexts).AppendLine();

			text.Append("evals total=").Append(p.EvalsTotal)
				.Append(" failed=").Append(p.EvalsFailed)
				.Append(" timeouts=").Append(p.Timeouts)
				.Append(" last=").Append(p.LastEvalTime.TotalMilliseconds.ToString("F2")).Append("ms")
				.Append(" lastCpu=").Append(p.LastEvalCpuTime.TotalMilliseconds.ToString("F2")).Append("ms").AppendLine();

			text.Append("commands pending=").Append(p.PendingCommands)
				.Append(" | tick last=").Append(isolate.TickMillisecondsLast.ToString("F2")).Append("ms")
				.Append(" max=").Append(isolate.TickMillisecondsMax.ToString("F2")).Append("ms").AppendLine();

			text.Append("host calls total=").Append(isolate.HostCalls)
				.Append(" lastTick=").Append(isolate.HostCallsLastTick)
				.Append(" | results pending=").Append(isolate.PendingResults)
				.Append(" | promises pending=").Append(isolate.PendingPromises);

			return text.ToString();
		}
	}
}
#endif
