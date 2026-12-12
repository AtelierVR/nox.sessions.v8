using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Nox.CCK.Scripting;
using Nox.Entities;
using Nox.Players;
using Nox.Scripting;
using Nox.V8;
using Nox.V8.Runtime;
using UnityEngine;
using Logger = Nox.CCK.Utils.Logger;

namespace Nox.Sessions.V8.Runtime {
	public class V8BackingSession : MonoBehaviour, IV8Backing {
		public V8BackingModule module;
		public IV8Script       Script;

		/// <summary>
		/// Tags that identify the context this backing runs in (e.g. <c>"session"</c>, <c>"avatar"</c>).
		/// Only modules whose <c>Tags</c> list is empty or shares at least one tag with this list are bound.
		/// </summary>
		public string[] Tags = { "session" };

		private bool               _initialized;
		private bool               _initializing;
		private bool               _awakeInvoked;
		private bool               _startInvoked;
		private V8ScriptingContext _context;
		private const int          SCRIPT_TIMEOUT_MS = 10000;

		/// <summary>Cache of the resolved exported functions, keyed by hook name.</summary>
		private readonly Dictionary<string, bool> _methodCache = new(StringComparer.Ordinal);

		/// <summary>Cache of the <c>module::export</c> targets, keyed by hook name (no per-call string).</summary>
		private readonly Dictionary<string, string> _targets = new(StringComparer.Ordinal);

		/// <summary>Même cache en UTF-8 : <see cref="V8Isolate.Post"/> consomme des octets, pas une chaîne.</summary>
		private readonly Dictionary<string, byte[]> _targetsUtf8 = new(StringComparer.Ordinal);

		/// <summary>Exports nommés de type variable : réécrits avant chaque hook pour rester à jour.</summary>
		private readonly List<(string Module, string Name, IScriptingPropertyDefinition Binding)> _liveExports = new();

		/// <summary>Frame de la dernière réécriture (un script peut recevoir plusieurs hooks par frame).</summary>
		private int _lastExportFrame = -1;

		/// <summary>Arguments réutilisés du hook de tick (pas de tableau ni de boxe par tick).</summary>
		private readonly object[] _tickArgs = new object[1];

		private HashSet<string> _eventNames = new(StringComparer.Ordinal);

		/// <summary>True once the isolate exists — i.e. once the session was ready and the script started.</summary>
		public bool Initialized
			=> _initialized;

		/// <summary>Expose the underlying isolate for <see cref="V8ScriptingContext"/> and the inspector.</summary>
		public V8Isolate Isolate { get; private set; }

		/// <summary>Module name under which the script is registered in the isolate.</summary>
		internal string ModuleName => "__main__";

		private const string ExportsModule = "exports";

		public async UniTask Initialize() {
			if (_initialized || _initializing)
				return;

			_initializing = true;
			try {
				Isolate = new V8Isolate(new V8IsolateOptions {
					Name             = $"session:{GetEntityId()}",
					MaxHeapBytes     = 64L * 1024 * 1024,
					DefaultTimeoutMs = SCRIPT_TIMEOUT_MS,
				});
				Isolate.OnEvent.AddListener(HandleJsEvent);

				var registry = Main.ScriptingAPI;
				_context = new V8ScriptingContext(this, registry);

				var source       = Script.GetContent();
				var namedImports = Nox.CCK.V8.V8ExportParser.ParseNamedImports(source);

				_liveExports.Clear();
				foreach (var definition in registry.Modules) {
					if (!ModuleMatchesTags(definition, Tags))
						continue;

					BindModule(definition, namedImports);
				}

				var eventNames = InjectTypedExports();
				_eventNames = new HashSet<string>(eventNames, StringComparer.Ordinal);
				Isolate.Global.AddClass("EventListener", CreateEventListener);

				var exports = Script.GetExports();

				Isolate.DefineModule(ExportsModule, exports.Keys);
				Isolate.AddModule(ModuleName, source);

				var evalTask = Isolate.RunModuleAsync(ModuleName, source);
				var evalResult = await evalTask.AsUniTask();
				if (Isolate == null)
					return;

				if (!evalResult.Ok) {
					Logger.LogError(new Exception($"Error evaluating script module: {evalResult.Error}"), this);
					Isolate.Dispose();
					Isolate = null;
					return;
				}

				try {
					foreach (var prop in exports)
						SetExports(prop.Key, prop.Value);
				} catch (Exception e) {
					Logger.LogError(e, this);
				}

				_methodCache.Clear();
				_targets.Clear();
				_targetsUtf8.Clear();
				_initialized = true;
				Main.CoreAPI.EventAPI.Emit("v8_engine_created", this, Isolate);

				Invoke("onAwake");
				Invoke("onStart");
			} catch (Exception e) {
				Isolate = null;
				Logger.LogError(e, this);
			} finally {
				_initializing = false;
			}
		}

		private readonly Dictionary<string, object> _eventHandlers = new(StringComparer.Ordinal);
		private readonly Dictionary<string, object> _eventTargets  = new(StringComparer.Ordinal);
		private readonly Dictionary<string, V8EventListener> _listeners = new(StringComparer.Ordinal);
		private readonly Nox.CCK.V8.V8ScriptHandle  _scriptHandle  = new("v8");

		private List<string> InjectTypedExports() {
			var eventNames = new List<string>();
			if (Isolate == null)
				return eventNames;

			try {
				var content = Script.GetContent();
				if (string.IsNullOrEmpty(content))
					return eventNames;

				var declarations = Nox.CCK.V8.V8ExportParser.Parse(content);
				var exports      = Script.GetExports();
				foreach (var decl in declarations) {
					if (decl.IsEvent) {
						eventNames.Add(decl.Name);
						_scriptHandle.RegisterEvent(decl.Name);
						BindUnityEvent(decl.Name, exports);
						continue;
					}
					if (exports.TryGetValue(decl.Name, out var value)) {
						Isolate.SetGlobal(decl.Name, _context?.ToScript(value) ?? value);
					} else if (!string.IsNullOrEmpty(decl.DefaultValue)) {
						var type   = Nox.CCK.V8.V8ExportParser.ResolveType(decl.TypeName, decl.DefaultValue);
						var parsed = Nox.CCK.V8.V8ExportParser.ParseDefaultValue(decl.DefaultValue, type);
						Isolate.SetGlobal(decl.Name, parsed);
					}
				}

				foreach (var pair in exports)
					if (pair.Value is UnityEngine.Events.UnityEventBase && !_eventTargets.ContainsKey(pair.Key)) {
						eventNames.Add(pair.Key);
						_scriptHandle.RegisterEvent(pair.Key);
						BindUnityEvent(pair.Key, exports);
					}
			} catch (Exception e) {
				Logger.LogError(new Exception($"Error injecting typed exports: {e.Message}", e), this);
			}
			return eventNames;
		}

		private void BindUnityEvent(string name, Dictionary<string, object> exports) {
			if (!exports.TryGetValue(name, out var value) || value is not UnityEngine.Events.UnityEventBase target)
				return;

			_eventTargets[name] = target;
		}

		private object CreateEventListener(object[] args) {
			var name = HostArgument(args, 0);
			if (string.IsNullOrEmpty(name) || !_eventTargets.TryGetValue(name, out var target))
				return null;
			if (target is not UnityEngine.Events.UnityEventBase unityEvent)
				return null;

			return ListenerExport(name, unityEvent);
		}

		private V8Value ListenerExport(string name, UnityEngine.Events.UnityEventBase target) {
			if (!_listeners.TryGetValue(name, out var listener)) {
				listener = new V8EventListener(Isolate, target);
				_listeners[name] = listener;
			}

			return V8Value.HostObject(listener.Bind()
				.Select(binding => new KeyValuePair<string, V8Value>(binding.Name, V8Value.Method(binding.HostId))));
		}

		private void UnbindUnityEvents() {
			foreach (var listener in _listeners.Values)
				listener.Unbind();
			_listeners.Clear();
			_eventHandlers.Clear();
			_eventTargets.Clear();
		}

		private void HandleJsEvent(string name, string argsJson) {
			if (Script == null)
				return;

			var exports = Script.GetExports();
			if (!exports.TryGetValue(name, out var value) || value == null)
				return;

			try {
				var args = JArray.Parse(argsJson);
				_scriptHandle.GetEvent(name)?.Emit(args.ToObject<object[]>());
				var eventType = value.GetType();
				if (eventType == typeof(UnityEngine.Events.UnityEvent)) {
					((UnityEngine.Events.UnityEvent)value).Invoke();
				} else if (eventType.IsGenericType && eventType.GetGenericTypeDefinition() == typeof(UnityEngine.Events.UnityEvent<>)) {
					var argType = eventType.GetGenericArguments()[0];
					var method  = typeof(V8BackingSession).GetMethod(
						nameof(InvokeEvent1),
						BindingFlags.NonPublic | BindingFlags.Static
					).MakeGenericMethod(argType);
					method.Invoke(null, new object[] { value, args.Count > 0 ? args[0].ToObject(argType) : default });
				} else if (eventType.IsGenericType && eventType.GetGenericTypeDefinition() == typeof(UnityEngine.Events.UnityEvent<,>)) {
					var argTypes = eventType.GetGenericArguments();
					var method   = typeof(V8BackingSession).GetMethod(
						nameof(InvokeEvent2),
						BindingFlags.NonPublic | BindingFlags.Static
					).MakeGenericMethod(argTypes);
					method.Invoke(null, new object[] { value, args.Count > 0 ? args[0].ToObject(argTypes[0]) : default, args.Count > 1 ? args[1].ToObject(argTypes[1]) : default });
				}
			} catch (Exception e) {
				Logger.LogError(new Exception($"Error invoking event '{name}': {e.Message}", e), this);
			}
		}

		private static void InvokeEvent1<T>(object target, T arg)
			=> ((UnityEngine.Events.UnityEvent<T>)target).Invoke(arg);

		private static void InvokeEvent2<T1, T2>(object target, T1 arg1, T2 arg2)
			=> ((UnityEngine.Events.UnityEvent<T1, T2>)target).Invoke(arg1, arg2);

		private void SetExports(string property, object value) {
			try {
				if (Isolate == null)
					return;
				if (value is UnityEngine.Events.UnityEventBase unityEvent)
					Isolate.SetExport(ExportsModule, property, ListenerExport(property, unityEvent));
				else
					Isolate.SetExport(ExportsModule, property, _context?.ToGlobal(value) ?? value);
			} catch (Exception e) {
				Logger.LogError(new Exception($"Error setting export '{property}': {e.Message}", e), this);
			}
		}

		/// <summary>Chemin de l'export appelé par un hook (<c>__main__::onUpdate</c>), mémorisé en texte et en UTF-8.</summary>
		private string Target(string method) {
			if (!_targets.TryGetValue(method, out var target)) {
				target = $"{ModuleName}::{method}";
				_targets[method] = target;
			}

			return target;
		}

		/// <summary>Version UTF-8 du chemin d'un hook, calculée une fois (le natif l'attend en octets).</summary>
		private byte[] TargetBytes(string method) {
			if (!_targetsUtf8.TryGetValue(method, out var bytes)) {
				bytes = System.Text.Encoding.UTF8.GetBytes(Target(method));
				_targetsUtf8[method] = bytes;
			}

			return bytes;
		}

		/// <summary>Convertit les arguments .NET en tableau d'arguments (valeurs prêtes pour le codec binaire).</summary>
		private object[] ToArgs(object[] args) {
			if (args == null || args.Length == 0)
				return Array.Empty<object>();
			var converted = new object[args.Length];
			for (var i = 0; i < args.Length; i++)
				converted[i] = _context?.ToScript(args[i]) ?? args[i];
			return converted;
		}

		/// <summary>
		/// Un export nommé de variable est une valeur figée au moment du chargement : V8 ne sait pas
		/// /// exposer un binding vivant dans un module synthétique. On la réécrit donc avant chaque hook,
		/// pour que <c>import { all }</c> suive l'état courant (joueurs, équipes, compteurs, ...).
		/// </summary>
		private void RefreshLiveExports() {
			var context = _context;
			if (context == null || Isolate == null || _liveExports.Count == 0)
				return;

			if (Application.isPlaying) {
				var frame = Time.frameCount;
				if (frame == _lastExportFrame)
					return;

				_lastExportFrame = frame;
			}

			for (var i = 0; i < _liveExports.Count; i++) {
				var (module, name, property) = _liveExports[i];
				try {
					Isolate.SetExport(module, name, context.ToGlobal(property.Getter(context)));
				} catch (Exception e) {
					Logger.LogError(new Exception($"Error refreshing export '{module}.{name}': {e.Message}", e), this);
				}
			}
		}

		public void Invoke(string method, params object[] args) {
			if (!_initialized)
				return;

			RefreshLiveExports();

			if (method == "onAwake") {
				if (_awakeInvoked)
					return;
				_awakeInvoked = true;
			} else if (method == "onStart") {
				if (_startInvoked)
					return;
				_startInvoked = true;
			}

			if (_eventNames.Contains(method))
				return;

			// Checked before the async call: a hook the script does not export must not start a state
			// machine (and allocate) on every frame it is invoked.
			if (_methodCache.TryGetValue(method, out var known)) {
				if (!known)
					return;

				// Already resolved: no Task, no TCS, no continuation. An exception still surfaces through the
				// unclaimed result event of the isolate.
				try {
					Isolate.Post(TargetBytes(method), ToArgs(args));
				} catch (Exception e) {
					Logger.LogError(new Exception($"Error invoking method '{method}'", e), this);
				}
				return;
			}

			InvokeAsync(method, args).Forget();
		}

		private async UniTaskVoid InvokeAsync(string method, object[] args) {
			try {
				if (!_initialized)
					return;

				if (_methodCache.TryGetValue(method, out var known) && !known)
					return;

				var target = Target(method);
				var result = await Isolate.CallAsync(target, ToArgs(args)).AsUniTask();
				if (Isolate == null)
					return;

				Resolve(target, method, result);
			} catch (V8MissingException) {
			} catch (Exception e) {
				Logger.LogError(new Exception($"Error invoking method '{method}'", e), this);
			}
		}

		/// <summary>
		/// Met à jour le cache de résolution et remonte les erreurs réelles.
		/// Un export absent est un cas normal (hook non implémenté) : il est mémorisé et silencieux.
		/// </summary>
		private void Resolve(string target, string method, V8Result result) {
			if (result.Ok) {
				_methodCache[method] = true;
				return;
			}

			if (result.Kind == V8ErrorKind.Missing) {
				_methodCache[method] = false;
				return;
			}

			throw V8Exception.From(target, result);
		}

		public object Call(string method, object[] args) {
			try {
				if (!_initialized)
					return null;

				if (_methodCache.TryGetValue(method, out var known) && !known)
					return null;

				var target = $"{ModuleName}::{method}";
				var task   = Isolate.CallAsync(target, ToArgs(args));
				while (!task.IsCompleted)
					Isolate.Tick();
				var result = task.Result;
				Resolve(target, method, result);
				return ParseResult(result.Value);
			} catch (V8MissingException) {
				return null;
			} catch (Exception e) {
				Logger.LogError(new Exception($"Error invoking method '{method}'", e), this);
				return null;
			}
		}

		public T Call<T>(string method, object[] args) {
			try {
				if (!_initialized)
					return default;

				if (_methodCache.TryGetValue(method, out var known) && !known)
					return default;

				var target = $"{ModuleName}::{method}";
				var task   = Isolate.CallAsync(target, ToArgs(args));
				while (!task.IsCompleted)
					Isolate.Tick();
				var result = task.Result;
				Resolve(target, method, result);
				return ConvertResult<T>(result.Value);
			} catch (V8MissingException) {
				return default;
			} catch (Exception e) {
				Logger.LogError(new Exception($"Error invoking method '{method}'", e), this);
				return default;
			}
		}

		private static object ParseResult(string value) {
			if (string.IsNullOrEmpty(value))
				return null;
			try {
				var token = JToken.Parse(value);
				return token.ToObject<object>();
			} catch {
				return value;
			}
		}

		private static T ConvertResult<T>(string value) {
			if (string.IsNullOrEmpty(value))
				return default;
			try {
				var token = JToken.Parse(value);
				return token.ToObject<T>();
			} catch {
				return default;
			}
		}

		public void OnDestroy() {
			UnbindUnityEvents();

			if (Isolate != null)
				Isolate.OnEvent.RemoveListener(HandleJsEvent);

			// The isolate is gone: a V8Script that still holds this backing must not consider it
			// started, otherwise its hooks are silently dropped instead of reaching a new backing.
			_initialized = false;

			if (Isolate != null) {
				Main.CoreAPI.EventAPI.Emit("v8_engine_destroyed", this, Isolate);
				_context?.Dispose();
				Isolate.Dispose();
				Isolate = null;
				_methodCache.Clear();
				_targets.Clear();
				_targetsUtf8.Clear();
			}
		}

		public void OnSessionSelected()
			=> Invoke("onSessionSelected");

		public void OnSessionDeselected()
			=> Invoke("onSessionDeselected");

		public void OnPlayerJoined(IPlayer player)
			=> Invoke("onPlayerJoined", player);

		public void OnPlayerLeft(IPlayer player)
			=> Invoke("onPlayerLeft", player);

		public void OnAuthorityTransferred(IPlayer player)
			=> Invoke("onAuthorityTransferred", player);

		public void OnEvent(long @event, byte[] raw, IPlayer sender)
			=> Invoke("onEvent", @event, raw, sender);

		public void OnTick(long tick) {
				if (InvokeTick(tick))
					return;

				_tickArgs[0] = tick;
				Invoke("onTick", _tickArgs);
			}

			/// <summary>
			/// Appel <c>onTick</c> sans tableau d'arguments ni boxe du <c>long</c> : le tick est encodé
			/// directement. Rend <c>false</c> quand le hook n'est pas encore résolu (le chemin générique
			/// s'en charge une seule fois).
			/// </summary>
			private bool InvokeTick(long tick) {
				if (!_initialized || Isolate == null)
					return true;

				if (_eventNames.Contains(OnTickHook))
					return true;

				if (!_methodCache.TryGetValue(OnTickHook, out var known))
					return false;

				if (!known)
					return true;

				try {
					Isolate.PostNumber(TargetBytes(OnTickHook), tick);
				} catch (Exception e) {
					Logger.LogError(new Exception("Error invoking method 'onTick'", e), this);
				}

				return true;
			}

			private const string OnTickHook = "onTick";

		public void OnTickRateChanged(int tickRate)
			=> Invoke("onTickRateChanged", tickRate);

		public void OnReconnecting(int attempt)
			=> Invoke("onReconnecting", attempt);

		public void OnReconnected()
			=> Invoke("onReconnected");

		public void OnConnected()
			=> Invoke("onConnected");

		public void OnDisconnected(string reason)
			=> Invoke("onDisconnected", reason);

		/// <summary>
		/// Gizmo hook. A script call is not synchronous: <c>onGizmo</c> is queued and the isolate runs it on its
		/// next tick, i.e. outside the drawing pass, where the editor Handles API has no context.
		/// Gizmos are an authoring aid, so the hook is only forwarded outside play mode.
		/// </summary>
		public void OnDrawGizmos() {
			if (Application.isPlaying)
				return;

			Invoke("onGizmo");
		}

		/// <summary>Forward a new entity of the session (spawn).</summary>
		public void OnEntitySpawned(IEntity entity)
			=> Invoke("onEntitySpawned", entity);

		/// <summary>Forward an entity that left the session (despawn / remove).</summary>
		public void OnEntityRemoved(IEntity entity)
			=> Invoke("onEntityRemoved", entity);

		/// <summary>Forward the new owner of an entity and the one it replaces.</summary>
		public void OnOwnershipChanged(IEntity entity, IPlayer @new, IPlayer old)
			=> Invoke("onOwnershipChanged", entity, @new, old);

		/// <summary>
		/// Ask the script whether an ownership request may be granted, through its
		/// <c>onOwnershipRequested(entity, requester, receiver)</c> hook.
		/// </summary>
		/// <returns>
		/// Whether the script answered with a boolean (<c>false</c> when it has no such hook, when it
		/// returns nothing or when it returns anything else than a boolean: it then leaves the decision
		/// to the other scripts).
		/// </returns>
		public bool TryDecideOwnership(
			IEntity entity,
			IPlayer requester,
			IPlayer receiver,
			out bool accepted
		) {
			accepted = true;

				if (!_initialized)
				return false;

			if (Call<object>("onOwnershipRequested", new object[] { entity, requester, receiver }) is not bool answer)
				return false;

			accepted = answer;
			return true;
		}

		// ---- module source generation ---------------------------------------------------------------

		private static bool ModuleMatchesTags(IScriptingModuleDefinition module, IReadOnlyList<string> backendTags) {
			if (module.Tags.Count == 0 || backendTags == null || backendTags.Count == 0)
				return true;
			return module.Tags.Any(backendTags.Contains);
		}

		/// <summary>
		/// Declares the scripting module as a synthetic module and fills its bindings directly from
		/// .NET: the default export is a live proxy resolving every member on access, method exports
		/// are host callbacks. No JavaScript source is generated or evaluated.
		/// </summary>
		private void BindModule(
			IScriptingModuleDefinition definition,
			HashSet<(string Module, string Name)> namedImports
		) {
			var moduleId = definition.Id.Resolve(NameResolver.snake_case_style);
			var bindings = new Dictionary<string, IScriptingBindingDefinition>(StringComparer.Ordinal);
			var names    = new List<string>();
			var exports  = new List<KeyValuePair<string, V8Value>>();

			foreach (var binding in definition.Bindings) {
				if (binding is IScriptingTypeConverterDefinition type) {
					var typeName = binding.Name.Resolve(NameResolver.PascalCaseStyle);
					bindings[typeName] = binding;
					names.Add(typeName);
					exports.Add(new(typeName, CreateTypeExport(type)));
					continue;
				}

				var name = binding.Name.Resolve(NameResolver.camelCaseStyle);
				if (binding is IScriptingDefaultDefinition) {
					exports.Add(new("default", CreateDefaultExport((IScriptingDefaultDefinition)binding, name)));
					continue;
				}

				bindings[name] = binding;
				names.Add(name);
				exports.Add(new(name, CreateNamedExport(binding, name)));

				if (binding is IScriptingPropertyDefinition property && namedImports.Contains((moduleId, name)))
					_liveExports.Add((moduleId, name, property));
			}

			if (!exports.Any(e => e.Key == "default"))
				exports.Add(new("default", CreateNamespace(bindings)));

			Isolate.DefineModule(moduleId, names);
			foreach (var export in exports)
				Isolate.SetExport(moduleId, export.Key, export.Value);
		}

		/// <summary>Named export: a callable for methods, the resolved value for variables.</summary>
		private V8Value CreateNamedExport(IScriptingBindingDefinition binding, string name) {
			switch (binding) {
				case IScriptingSyncMethodDefinition method: {
					var handler = method.Handler;
					return V8Value.HostFunction(V8Runtime.RegisterHost(args => InvokeBinding(handler, ManagedArgs(args))));
				}
				case IScriptingAsyncMethodDefinition method: {
					var handler = method.Handler;
					return V8Value.HostFunction(V8Runtime.RegisterHost(args => InvokeAsyncBinding(handler, ManagedArgs(args))));
				}
				case IScriptingPropertyDefinition property: {
					var context = _context;
					try {
						return context == null
							? V8Value.Undefined
							: V8Value.From(context.ToGlobal(property.Getter?.Invoke(context)));
					} catch (Exception e) {
						Logger.LogError(new Exception($"Error reading property '{name}': {e.Message}", e), this);
						return V8Value.Undefined;
					}
				}
				default:
					return V8Value.Undefined;
			}
		}

		/// <summary>
		/// Type export, laid out like the Jint backend: the constructor under the type name and under
		/// <c>from</c>, the static methods as host callables, the static values as snapshots.
		/// </summary>
		private V8Value CreateTypeExport(IScriptingTypeConverterDefinition definition) {
			var converter = definition.Converter;
			var type      = converter.HandledType;
			var entries   = new List<KeyValuePair<string, V8Value>> {
				new("Name", V8Value.StringValue(type.Name)),
			};

			if (converter.Constructor != null) {
				var constructor = converter.Constructor;
				var construct   = V8Value.HostFunction(V8Runtime.RegisterHost(args => InvokeConstructor(constructor, type, args)));
				entries.Add(new(type.Name, construct));
				entries.Add(new("from", construct));
			}

			foreach (var binding in converter.StaticBindings) {
				var name = binding.Name.Resolve(NameResolver.camelCaseStyle);
				switch (binding) {
					case IScriptingTypeSyncMethod method: {
						var handler = method.Handler;
						entries.Add(new(name, V8Value.Method(V8Runtime.RegisterHost(args => InvokeStaticBinding(handler, ManagedArgs(args))))));
						break;
					}
					case IScriptingTypeAsyncMethod method: {
						var handler = method.Handler;
						entries.Add(new(name, V8Value.Method(V8Runtime.RegisterHost(args => InvokeStaticAsyncBinding(handler, ManagedArgs(args))))));
						break;
					}
					case IScriptingTypeProperty property: {
						var context = _context;
						try {
							entries.Add(new(name, context == null
								? V8Value.Undefined
								: V8Value.From(context.ToGlobal(property.Getter(context, null)))));
						} catch (Exception e) {
							Logger.LogError(new Exception($"Error reading static '{type.Name}.{name}': {e.Message}", e), this);
							entries.Add(new(name, V8Value.Undefined));
						}
						break;
					}
				}
			}

			return V8Value.HostObject(entries);
		}

		/// <summary>
		/// Builds a converter value from the script arguments: a single structured object is read through the
		/// converter bindings, the ordered arguments are handed to the constructor as they are.
		/// </summary>
		private object InvokeConstructor(Func<IScriptingContext, object[], object> constructor, Type type, object[] args) {
			var context = _context;
			if (context == null)
				return null;

			try {
				var managed = ManagedArgs(args);
				return context.ToGlobal(managed.Length == 1
					? context.FromScript(managed[0], type)
					: constructor(context, managed));
			} catch (Exception e) {
				Logger.LogError(e, this);
				return null;
			}
		}

		private object InvokeStaticBinding(Func<IScriptingContext, object, object[], object> handler, object[] args) {
			var context = _context;
			if (context == null || handler == null)
				return null;

			try {
				return context.ToGlobal(handler(context, null, args));
			} catch (Exception e) {
				Logger.LogError(e, this);
				return null;
			}
		}

		private async Task<object> InvokeStaticAsyncBinding(Func<IScriptingContext, object, object[], UniTask<object>> handler, object[] args) {
			var context = _context;
			if (context == null || handler == null)
				return null;

			try {
				return context.ToGlobal(await handler(context, null, args));
			} catch (Exception e) {
				Logger.LogError(e, this);
				return null;
			}
		}

		/// <summary>
		/// Default export when the module declares none: a live proxy over the whole namespace, so
		/// <c>import time from "time"; time.deltaTime</c> reads the getter on every access.
		/// </summary>
		private V8Value CreateNamespace(Dictionary<string, IScriptingBindingDefinition> bindings) {
			var entries  = new List<KeyValuePair<string, V8Value>>(bindings.Count);
			var getterId = V8Runtime.RegisterHost(args => ReadBinding(bindings, args));
			var setterId = V8Runtime.RegisterHost(args => WriteBinding(bindings, args));

			foreach (var pair in bindings) {
				switch (pair.Value) {
					case IScriptingSyncMethodDefinition method: {
						var handler = method.Handler;
						entries.Add(new(pair.Key, V8Value.Method(V8Runtime.RegisterHost(args => InvokeBinding(handler, ManagedArgs(args))))));
						break;
					}
					case IScriptingAsyncMethodDefinition method: {
						var handler = method.Handler;
						entries.Add(new(pair.Key, V8Value.Method(V8Runtime.RegisterHost(args => InvokeAsyncBinding(handler, ManagedArgs(args))))));
						break;
					}
					case IScriptingPropertyDefinition property:
						entries.Add(new(pair.Key, V8Value.Property(getterId, property.Setter != null ? setterId : 0)));
						break;
					case IScriptingTypeConverterDefinition type:
						entries.Add(new(pair.Key, CreateTypeExport(type)));
						break;
				}
			}

			return V8Value.HostObject(entries);
		}

		/// <summary>Lecture d'un membre du namespace : le nom vient du payload de l'accesseur.</summary>
		private object ReadBinding(Dictionary<string, IScriptingBindingDefinition> bindings, object[] args) {
			var context = _context;
			if (context == null || HostArgument(args, 0) is not string name || !bindings.TryGetValue(name, out var binding))
				return null;
			if (binding is not IScriptingPropertyDefinition property)
				return null;

			try {
				return context.ToGlobal(property.Getter?.Invoke(context));
			} catch (Exception e) {
				Logger.LogError(new Exception($"Error reading member '{name}': {e.Message}", e), this);
				return null;
			}
		}

		/// <summary>Écriture d'un membre du namespace (payload <c>[nom, valeur]</c>).</summary>
		private object WriteBinding(Dictionary<string, IScriptingBindingDefinition> bindings, object[] args) {
			var context = _context;
			if (context == null || args == null || args.Length < 2)
				return null;
			if (HostArgument(args, 0) is not string name || !bindings.TryGetValue(name, out var binding))
				return null;
			if (binding is not IScriptingPropertyDefinition property || property.Setter == null)
				return null;

			try {
				property.Setter(context, context.ToManaged(args[1]));
			} catch (Exception e) {
				Logger.LogError(new Exception($"Error writing property '{name}': {e.Message}", e), this);
			}

			return null;
		}

		/// <summary>Argument texte d'un appel hôte (le natif transmet des <see cref="V8Value"/>).</summary>
		private static string HostArgument(object[] args, int index)
			=> args != null && args.Length > index && args[index] is V8Value value && value.Kind == V8ValueKind.String
				? value.Text
				: null;

		/// <summary>Arguments d'un appel de méthode, convertis en objets .NET.</summary>
		private object[] ManagedArgs(object[] args) {
			if (args == null)
				return Array.Empty<object>();

			var context = _context;
			var managed = new object[args.Length];
			for (var i = 0; i < managed.Length; i++)
				managed[i] = context != null
					? context.ToManaged(args[i])
					: V8Value.ToManaged(args[i], Isolate);

			return managed;
		}

		private V8Value CreateDefaultExport(IScriptingDefaultDefinition definition, string name) {
			if (definition.AsyncHandler != null) {
				var handler = definition.AsyncHandler;
				return V8Value.HostFunction(V8Runtime.RegisterHost(args => InvokeAsyncBinding(handler, ManagedArgs(args))));
			}
			if (definition.Handler != null) {
				var handler = definition.Handler;
				return V8Value.HostFunction(V8Runtime.RegisterHost(args => InvokeBinding(handler, ManagedArgs(args))));
			}
			if (definition.Getter != null) {
				var getter  = definition.Getter;
				var context = _context;
				if (context == null)
					return V8Value.Undefined;

				try {
					var value = context.ToGlobal(getter(context));
					return value is V8Value converted ? converted : V8Value.From(value);
				} catch (Exception e) {
					Logger.LogError(new Exception($"Error reading default export '{name}': {e.Message}", e), this);
					return V8Value.Undefined;
				}
			}
			return V8Value.Undefined;
		}

		private object InvokeBinding(Func<IScriptingContext, object[], object> handler, object[] args) {
			var context = _context;
			if (context == null || handler == null)
				return null;

			try {
				return context.ToGlobal(handler(context, args));
			} catch (Exception e) {
				Logger.LogError(e, this);
				return null;
			}
		}

		private async Task<object> InvokeAsyncBinding(Func<IScriptingContext, object[], UniTask<object>> handler, object[] args) {
			var context = _context;
			if (context == null || handler == null)
				return null;

			try {
				return context.ToGlobal(await handler(context, args));
			} catch (Exception e) {
				Logger.LogError(e, this);
				return null;
			}
		}
	}
}
