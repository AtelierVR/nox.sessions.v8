using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;
using Nox.CCK.Utils;
using Nox.Entities;
using Nox.Players;
using Nox.V8;
using Nox.Worlds;
using UnityEngine;
using Logger = Nox.CCK.Utils.Logger;

namespace Nox.Sessions.V8.Runtime {
	/// <summary>
	/// Owns the world scripts of a session: creates one <see cref="V8BackingSession"/> per
	/// <see cref="IV8Script"/> and forwards the session events to them.
	/// <para>
	/// The scripts are not started at scene load but as soon as the session is <b>ready</b> (loaded,
	/// with its local player registered). Started earlier, a script reading the session at load time
	/// would freeze a null <c>players.local</c> and an empty <c>players.all</c>.
	/// <c>onAwake</c>/<c>onStart</c> are then invoked once, when the script actually starts.
	/// </para>
	/// </summary>
	public class V8BackingModule : MonoBehaviour, ISessionModule, IOwnershipDecision, IOwnershipListener {
		/// <summary>
		/// Ticks to wait for the local player before starting the scripts anyway, so a session that
		/// never provides one does not leave the world scripts dormant.
		/// </summary>
		private const int ReadyTimeoutTicks = 120;

		#region Internal

		public static bool Check(IWorldDescriptor descriptor) {
			var modules = descriptor.GetModules<V8BackingModule>();

			var module = modules.Length switch {
				1 => modules.FirstOrDefault(),
				0 => descriptor.Anchor.AddComponent<V8BackingModule>(),
				_ => null
			};

			if (module)
				return true;

			Logger.LogError("Verify that the World prefab has a valid FellInVoidWorldModule component.");
			return false;
		}

		public UniTask<bool> Setup(IRuntimeWorld runtime)
			=> UniTask.FromResult(true);

		#endregion

		public ISession Session;
		public List<V8BackingSession> backings = new();

		/// <summary>Ticks elapsed since the scene was loaded while waiting for the local player.</summary>
		private int _pendingTicks;

		/// <summary>Whether the session is currently connected (replayed to scripts starting late).</summary>
		private bool _connected;

		/// <summary>Container of the scene instance that owns the scripts (the value given by <see cref="OnSceneLoaded"/>).</summary>
		private GameObject _anchor;

		/// <summary>
		/// True while at least one script has not been started. The scripts are started as soon as the
		/// session is <b>ready</b>, not at scene load: a script created before the local player is
		/// registered reads a null <c>players.local</c> and an empty <c>players.all</c>.
		/// </summary>
		private bool Pending {
			get {
				for (var i = 0; i < backings.Count; i++) {
					var backing = backings[i];
					if (backing && !backing.Initialized)
						return true;
				}

				return false;
			}
		}

		/// <summary>
		/// The session is loaded and its local player is registered (or the wait timed out).
		/// </summary>
		private bool Ready
			=> Session != null && (Session.LocalPlayer != null || _pendingTicks >= ReadyTimeoutTicks);

		/// <summary>The current scene-instance container, or <c>null</c> when it cannot be resolved.</summary>
		private GameObject CurrentAnchor {
			get {
				if (_anchor)
					return _anchor;

				var dimensions = Session?.Dimensions;
				if (dimensions != null && dimensions.IsLoaded(0) && dimensions.GetAnchor(0) is { } anchor)
					return _anchor = anchor;

				return transform.root != null
					? transform.root.gameObject
					: null;
			}
		}

		/// <summary>
		/// Registers every <see cref="IV8Script"/> of the current scene instance that has no backing,
		/// and drops the references destroyed with a previous instance.
		/// <para>
		/// Only the module located <b>inside</b> the instance container may own its scripts. The template
		/// built by <c>WorldSetup</c> (<c>[Reference] T</c>) shares the scene with the live instance and
		/// is itself an <see cref="ISessionModule"/>: without this guard it registered backings on the
		/// live scripts (sharing the very same components), then destroyed them on its own teardown,
		/// leaving the live instance with dead backings and frozen scripts.
		/// </para>
		/// </summary>
		private void EnsureBackings() {
			var anchor = CurrentAnchor;
			if (!anchor || !transform.IsChildOf(anchor.transform))
				return;

			foreach (var script in anchor.GetComponentsInChildren<IV8Script>(true)) {
				if (script == null)
					continue;
				if (backings.Any(backing => backing && ReferenceEquals(backing.Script, script)))
					continue;
				if (script is not MonoBehaviour mono)
					continue;

				var backing = mono.gameObject.GetOrAddComponent<V8BackingSession>();
				backing.module = this;
				backing.Script = script;
				backings.Add(backing);
			}

			backings.RemoveAll(backing => !backing);
		}

		/// <summary>Start the scripts waiting for the session to be ready.</summary>
		private void StartBackings() {
			if (!Pending || !Ready)
				return;

			_pendingTicks = 0;

			foreach (var backing in backings.Where(backing => backing)) {
				if (backing.Initialized)
					continue;

				StartBackingAsync(backing).Forget();
			}
		}

		private async UniTaskVoid StartBackingAsync(V8BackingSession backing) {
			if (!backing)
				return;

			await backing.Initialize();

			if (!backing || !backing.Initialized)
				return;

			if (_connected)
				backing.OnConnected();
		}

		public void OnSceneLoaded(IWorldDescriptor _0, int _1, GameObject anchor) {
			if (anchor)
				_anchor = anchor;

			EnsureBackings();

			_pendingTicks = 0;
			StartBackings();
		}

		public void OnSceneUnloaded(int index)
			=> backings.RemoveAll(b => !b);


		public void OnLoaded(ISession session) {
			Session = session;
			EnsureBackings();
			StartBackings();
		}

		public void OnDestroy() {
			foreach (var backing in backings.Where(backing => backing))
				Destroy(backing);
			backings.Clear();
			Session = null;
		}

		public void OnSessionSelected() {
			StartBackings();

			foreach (var backing in backings.Where(backing => backing))
				backing.OnSessionSelected();
		}

		public void OnSessionDeselected() {
			foreach (var backing in backings.Where(backing => backing))
				backing.OnSessionDeselected();
		}

		public void OnPlayerJoined(IPlayer player) {
			StartBackings();

			foreach (var backing in backings.Where(backing => backing))
				backing.OnPlayerJoined(player);
		}

		public void OnPlayerLeft(IPlayer player) {
			foreach (var backing in backings.Where(backing => backing))
				backing.OnPlayerLeft(player);
		}

		public void OnAuthorityTransferred(IPlayer @new) {
			foreach (var backing in backings.Where(backing => backing))
				backing.OnAuthorityTransferred(@new);
		}

		public void OnEvent(long @event, byte[] payload, IPlayer sender) {
			foreach (var backing in backings.Where(backing => backing))
				backing.OnEvent(@event, payload, sender);
		}

		public void OnTick(long tick) {
			// Still waiting for the local player: count the ticks so the wait cannot last forever.
			if (Pending) {
				_pendingTicks++;
				StartBackings();
			}

			for (var i = 0; i < backings.Count; i++) {
				var backing = backings[i];
				if (backing)
					backing.OnTick(tick);
			}
		}

		public void OnTickRateChanged(int tickRate) {
			foreach (var backing in backings.Where(backing => backing))
				backing.OnTickRateChanged(tickRate);
		}

		public void OnReconnecting(int attempt) {
			foreach (var backing in backings.Where(backing => backing))
				backing.OnReconnecting(attempt);
		}

		public void OnReconnected() {
			foreach (var backing in backings.Where(backing => backing))
				backing.OnReconnected();
		}

		public void OnConnected() {
			if (_connected)
				return;

			_connected = true;

			foreach (var backing in backings.Where(backing => backing))
				backing.OnConnected();
		}

		public void OnDisconnected(string reason) {
			_connected = false;

			foreach (var backing in backings.Where(backing => backing))
				backing.OnDisconnected(reason);
		}

		public void OnEntityRegistered(IEntity entity) {
			foreach (var backing in backings.Where(backing => backing))
				backing.OnEntitySpawned(entity);
		}

		public void OnEntityUnregistered(IEntity entity) {
			foreach (var backing in backings.Where(backing => backing))
				backing.OnEntityRemoved(entity);
		}

		public void OnOwnershipChanged(IEntity entity, IPlayer @new, IPlayer old) {
			foreach (var backing in backings.Where(backing => backing))
				backing.OnOwnershipChanged(entity, @new, old);
		}

		/// <summary>
		/// Ask the world scripts whether an ownership request may be granted, through their
		/// <c>onOwnershipRequested</c> hook. A single refusal wins.
		/// </summary>
		public bool TryDecideOwnership(
			IEntity entity,
			IPlayer requester,
			IPlayer receiver,
			out bool accepted
		) {
			accepted = true;
			var answered = false;

			foreach (var backing in backings.Where(backing => backing && backing.Initialized)) {
				if (!backing.TryDecideOwnership(entity, requester, receiver, out var script))
					continue;

				if (!script) {
					accepted = false;
					return true;
				}

				answered = true;
			}

			return answered;
		}
	}
}
