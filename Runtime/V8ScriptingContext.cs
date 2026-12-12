using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Cysharp.Threading.Tasks;
using Nox.CCK.Scripting;
using Nox.CCK.Utils;
using Nox.Scripting;
using Nox.V8;
using Nox.V8.Runtime;
using UnityEngine;

namespace Nox.Sessions.V8.Runtime {
	/// <summary>
	/// V8-specific <see cref="IScriptingContext"/> tied to a single
	/// <see cref="V8BackingSession"/> instance.
	/// </summary>
	sealed internal class V8ScriptingContext : IV8ScriptingContext, IDisposable {
		private readonly V8BackingSession _backing;
		private readonly IScriptingAPI _api;
		private readonly CancellationTokenSource _cts = new();

		/// <summary>Cache of the exact-type converter lookups (hits only).</summary>
		private readonly Dictionary<Type, IScriptingTypeConverter> _exactConverters = new();

		public V8ScriptingContext(V8BackingSession backing, IScriptingAPI api) {
			_backing = backing;
			_api     = api;
		}

		public IScriptingBackend Backend { get; set; }
		public ISession Session
			=> _backing.module?.Session;
		public GameObject ScriptObject
			=> _backing != null ? _backing.gameObject : null;
		public object Isolate
			=> _backing.Isolate;
		public CancellationToken CancellationToken
			=> _cts.Token;

		public void Dispose() {
			_cts.Cancel();
			_cts.Dispose();
		}

		/// <summary>Deepest object graph written for one value (the V8 transport is a JSON snapshot).</summary>
		private const int MAX_DEPTH = 4;

		/// <summary>Nodes written for one top-level value, so a huge graph can never stall the main thread.</summary>
		private const int MAX_NODES = 4000;

		/// <summary>Longest list / dictionary written.</summary>
		private const int MAX_ITEMS = 64;

		private int _budget;
		private int _nesting;
		private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

		/// <summary>
		/// Converts a C# value to a JSON-safe value, following the same steps as the Jint adapter
		/// (<c>ToValue</c> / <c>ToValueViaContext</c>): primitives, exceptions, JSON tokens, converter
		/// <c>ToScript</c>, converters that declare bindings (their readable properties), string-keyed
		/// dictionaries, arrays / enumerables, Unity objects, then a reflective fallback.
		/// <para>
		/// Jint hands out live facades whose getters are evaluated on demand. The V8 transport is
		/// JSON-only, so the facade is written as a depth-limited snapshot instead. Cycles (an object
		/// reachable from itself) are cut, never followed.
		/// </para>
		/// </summary>
		/// <summary>Ensemble de détection de cycles réutilisé d'un appel à l'autre (main thread uniquement).</summary>
		[ThreadStatic] private static HashSet<object> s_path;

		public object ToScript(object value) {
			var path = s_path ??= new HashSet<object>(ReferenceComparer.Instance);

			if (_nesting == 0) {
				_budget = MAX_NODES;
				path.Clear();
			}

			_nesting++;
			try {
				return ToScript(value, 0, path);
			} finally {
				_nesting--;
				if (_nesting == 0)
					path.Clear();
			}
		}

		/// <summary>
		/// Convertit une valeur destinée à <c>globalThis</c>. Un objet dont le type a un converter avec
		/// bindings reste vivant, comme avec Jint : ses propriétés (sandboxées) ET ses méthodes sont
		/// disponibles. Les value types restent des snapshots : boxés à chaque accès, un proxy keyé par
		/// la boîte ne serait jamais réutilisé.
		/// </summary>
		public object ToGlobal(object value) {
			if (value == null)
				return null;

			if (value is UnityEngine.Object unityObject) {
				if (!unityObject)
					return null;

				return LiveIfConverted(unityObject)
					?? V8Runtime.CreateLiveObject(unityObject);
			}

			return LiveIfConverted(value)
				?? ToScript(value);
		}

		private V8Value LiveIfConverted(object value) {
			var converter = _api?.ResolveConverter(value.GetType());
			if (converter == null || converter.Bindings.Count == 0 || value.GetType().IsValueType)
				return null;

			return Live(value, converter);
		}

		private readonly ConditionalWeakTable<object, LiveSlice> _liveObjects = new();
		private readonly Dictionary<ulong, WeakReference> _liveTargets = new();
		private ulong _nextTargetId;

		private sealed class LiveSlice {
			public V8Value Object;
		}

		private V8Value Live(object target, IScriptingTypeConverter converter) {
			if (_liveObjects.TryGetValue(target, out var cached))
				return cached.Object;

			var building = s_building ??= new HashSet<object>(ReferenceComparer.Instance);
			if (!building.Add(target))
				return V8Value.Null;

			try {
				var slice   = new LiveSlice();
				var entries = Members(target, converter);

				var id = ++_nextTargetId;
				entries.Add(new KeyValuePair<string, V8Value>(
					LIVE_TARGET_KEY,
					V8Value.NumberValue(id)
				));
				_liveTargets[id] = new WeakReference(target);

				slice.Object = V8Value.HostObject(entries);
				_liveObjects.Add(target, slice);
				return slice.Object;
			} finally {
				building.Remove(target);
			}
		}

		private const string LIVE_TARGET_KEY = "__target";

		/// <summary>
		/// Valeur reçue d'un script, vue côté C#. Un objet vivant repasse par sa vraie instance :
		/// sinon un <c>Buffer</c> (ou un objet converti) redeviendrait un simple dictionnaire.
		/// </summary>
		public object ToManaged(object value) {
			if (value is not V8Value encoded)
				return value;

			var target = LiveTarget(encoded);
			return target
				?? V8Value.ToManaged(encoded, _backing?.Isolate);
		}

		private object LiveTarget(V8Value value) {
			if (value.Kind != V8ValueKind.Object || value.Entries == null)
				return null;

			foreach (var entry in value.Entries) {
				if (entry.Key != LIVE_TARGET_KEY || entry.Value.Kind != V8ValueKind.Number)
					continue;

				var id = (ulong)entry.Value.Number;
				return _liveTargets.TryGetValue(id, out var reference)
					&& reference.Target is { } target
						? target
						: null;
			}

			return null;
		}

		/// <summary>
		/// Membres d'un objet vivant : une propriété du converter devient un accesseur JS, une méthode
		/// une fonction JS. Rien n'est calculé à la construction, chaque lecture / appel repasse par
		/// l'hôte avec la clé reçue.
		/// </summary>
		private List<KeyValuePair<string, V8Value>> Members(object target, IScriptingTypeConverter converter) {
			var entries = new List<KeyValuePair<string, V8Value>>(converter.Bindings.Count) {
				new("name", V8Value.StringValue(target is UnityEngine.Object unityObject
					? unityObject.name
					: target.GetType().Name)
				),
			};

			var getter = 0ul;
			var setter = 0ul;
			var events = new Dictionary<string, IScriptingTypeEventDefinition>(StringComparer.Ordinal);

			foreach (var binding in converter.Bindings) {
				var name = binding.Name.Resolve(NameResolver.camelCaseStyle);
				switch (binding) {
					case IScriptingTypeProperty property:
						if (getter == 0) {
							getter = V8Runtime.RegisterHost(args => ReadProperty(converter, target, args));
							setter = V8Runtime.RegisterHost(args => WriteProperty(converter, target, args));
						}

						entries.Add(new(name, V8Value.Property(getter, property.Setter != null ? setter : 0)));
						break;

					case IScriptingTypeSyncMethod method:
						entries.Add(new(name, V8Value.Method(V8Runtime.RegisterHost(
							call => InvokeMember(method.Handler, target, call)
						))));
						break;

					case IScriptingTypeAsyncMethod method:
						entries.Add(new(name, V8Value.Method(V8Runtime.RegisterHost(
							call => InvokeMemberAsync(method.Handler, target, call)
						))));
						break;

					case IScriptingTypeEventDefinition definition:
						events[name] = definition;
						entries.Add(new(name, EventObject(definition, target)));
						break;
				}
			}

			if (events.Count > 0) {
				entries.Add(new("on", V8Value.Method(V8Runtime.RegisterHost(
					call => SubscribeTo(events, target, call, once: false)
				))));
				entries.Add(new("once", V8Value.Method(V8Runtime.RegisterHost(
					call => SubscribeTo(events, target, call, once: true)
				))));
				entries.Add(new("off", V8Value.Method(V8Runtime.RegisterHost(
					call => UnsubscribeFrom(events, target, call)
				))));
				entries.Add(new("emit", V8Value.Method(V8Runtime.RegisterHost(
					call => EmitEvent(events, target, call)
				))));
			}

			return entries;
		}

		/// <summary><c>socket.data.on(handler)</c> : l'événement vu comme un objet à méthodes.</summary>
		private V8Value EventObject(IScriptingTypeEventDefinition definition, object target)
			=> V8Value.HostObject(new[] {
				new KeyValuePair<string, V8Value>("on", V8Value.Method(V8Runtime.RegisterHost(
					call => Subscribe(definition, target, Handler(call), false)
				))),
				new KeyValuePair<string, V8Value>("once", V8Value.Method(V8Runtime.RegisterHost(
					call => Subscribe(definition, target, Handler(call), true)
				))),
				new KeyValuePair<string, V8Value>("off", V8Value.Method(V8Runtime.RegisterHost(
					_ => Unsubscribe(definition, target)
				))),
				new KeyValuePair<string, V8Value>("emit", V8Value.Method(V8Runtime.RegisterHost(
					call => Emit(definition, target, Managed(call))
				))),
			});

		private Func<object[], object> Handler(object[] args)
			=> args != null && args.Length > 0
				? ToManaged(args[0]) as Func<object[], object>
				: null;

		private object Subscribe(IScriptingTypeEventDefinition definition, object target, Func<object[], object> handler, bool once) {
			if (handler == null)
				return null;

			Action<object[]> callback = args => handler(args);

			try {
				if (once)
					definition.AddOnceHandler(this, target, callback);
				else
					definition.AddHandler(this, target, callback);
			} catch (Exception e) {
				Warn($"{target.GetType().Name}.{definition.Name.Resolve(NameResolver.camelCaseStyle)}", e);
			}

			return null;
		}

		private object Unsubscribe(IScriptingTypeEventDefinition definition, object target) {
			try {
				definition.RemoveHandler(this, target, null);
			} catch (Exception e) {
				Warn($"{target.GetType().Name}.{definition.Name.Resolve(NameResolver.camelCaseStyle)}", e);
			}

			return null;
		}

		private object Emit(IScriptingTypeEventDefinition definition, object target, object[] args) {
			try {
				definition.Emit(this, target, args);
			} catch (Exception e) {
				Warn($"{target.GetType().Name}.{definition.Name.Resolve(NameResolver.camelCaseStyle)}", e);
			}

			return null;
		}

		private object SubscribeTo(Dictionary<string, IScriptingTypeEventDefinition> events, object target, object[] call, bool once) {
			var args = Managed(call);
			if (args.Length < 2 || args[0] is not string name || !events.TryGetValue(name, out var definition))
				return null;

			return Subscribe(definition, target, args[1] as Func<object[], object>, once);
		}

		private object UnsubscribeFrom(Dictionary<string, IScriptingTypeEventDefinition> events, object target, object[] call) {
			var args = Managed(call);
			if (args.Length < 1 || args[0] is not string name || !events.TryGetValue(name, out var definition))
				return null;

			return Unsubscribe(definition, target);
		}

		private object EmitEvent(Dictionary<string, IScriptingTypeEventDefinition> events, object target, object[] call) {
			var args = Managed(call);
			if (args.Length < 1 || args[0] is not string name || !events.TryGetValue(name, out var definition))
				return null;

			var payload = new object[args.Length - 1];
			Array.Copy(args, 1, payload, 0, payload.Length);
			return Emit(definition, target, payload);
		}

		private object ReadProperty(IScriptingTypeConverter converter, object target, object[] args) {
			var name = MemberName(args);
			if (string.IsNullOrEmpty(name) || FindBinding(converter, name) is not IScriptingTypeProperty property)
				return V8Value.Undefined;

			try {
				return ToGlobal(property.Getter(this, target));
			} catch (Exception e) {
				Warn($"{converter.HandledType.Name}.{name}", e);
				return V8Value.Null;
			}
		}

		private object WriteProperty(IScriptingTypeConverter converter, object target, object[] args) {
			var name = MemberName(args);
			if (string.IsNullOrEmpty(name) || args.Length < 2 || FindBinding(converter, name) is not IScriptingTypeProperty property || property.Setter == null)
				return null;

			try {
				property.Setter(this, target, ToManaged(args[1]));
			} catch (Exception e) {
				Warn($"{converter.HandledType.Name}.{name}", e);
			}

			return null;
		}

		/// <summary>Objets dont le slice est en cours de construction sur ce thread (cycles).</summary>
		[ThreadStatic] private static HashSet<object> s_building;

		private object InvokeMember(Func<IScriptingContext, object, object[], object> handler, object target, object[] args) {
			try {
				return ToGlobal(handler(this, target, Managed(args)));
			} catch (Exception e) {
				Warn($"{target.GetType().Name}.{handler.Method.Name}", e);
				return null;
			}
		}

		private async UniTask<object> InvokeMemberAsync(Func<IScriptingContext, object, object[], UniTask<object>> handler, object target, object[] args) {
			try {
				return ToGlobal(await handler(this, target, Managed(args)));
			} catch (Exception e) {
				Warn($"{target.GetType().Name}.{handler.Method.Name}", e);
				return null;
			}
		}

		private object[] Managed(object[] args) {
			if (args == null || args.Length == 0)
				return Array.Empty<object>();

			var managed = new object[args.Length];
			for (var i = 0; i < managed.Length; i++)
				managed[i] = ToManaged(args[i]);
			return managed;
		}

		private static string MemberName(object[] args)
			=> args != null && args.Length > 0 && args[0] is V8Value value && value.Kind == V8ValueKind.String
				? value.Text
				: null;

		private static IScriptingTypeBindingDefinition FindBinding(IScriptingTypeConverter converter, string name) {
			foreach (var binding in converter.Bindings)
				if (binding.Name.Resolve(NameResolver.camelCaseStyle) == name)
					return binding;

			return null;
		}

		private void Warn(string member, Exception e) {
			if (_warned.Add(member))
				UnityEngine.Debug.LogWarning($"{member}: {e.Message}");
		}

		private object ToScript(object value, int depth, HashSet<object> path) {
			if (value == null)
				return null;

			if (value is UnityEngine.Object destroyed && !destroyed)
				return null;

			var type = value.GetType();

			// Fast path: primitives and strings are never exposed through a converter.
			if (type.IsPrimitive || type == typeof(string))
				return value;
			if (type.IsEnum)
				return Convert.ToInt64(value);
			if (value is decimal || value is DateTime || value is DateTimeOffset || value is Guid || value is TimeSpan)
				return value.ToString();

			if (value is Newtonsoft.Json.Linq.JToken)
				return value;

			if (value is Exception ex)
				return new Dictionary<string, object> {
					["name"]    = ex.GetType().Name,
					["message"] = ex.Message,
					["stack"]   = $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}",
				};

			if (value is System.Threading.Tasks.Task<object> { IsCompleted: true } task)
				return task.IsFaulted || task.IsCanceled ? null : ToScript(task.Result, depth, path);

			if (--_budget < 0)
				return null;

			var isReference = !type.IsValueType;
			if (isReference && !path.Add(value))
				return null; // already being written higher in the graph

			try {
				var converter = _api?.ResolveConverter(type);
				if (converter != null) {
					if (converter.Bindings.Count > 0)
						return depth >= MAX_DEPTH
							? null
							: SnapshotInstance(converter, value, depth, path);

					var converted = converter.ToScript(this, value);
					if (!ReferenceEquals(converted, value))
						return ToScript(converted, depth + 1, path);
				}

				if (value is IDictionary<string, object> stringDict) {
					var result = new Dictionary<string, object>(stringDict.Count);
					foreach (var pair in stringDict) {
						if (result.Count >= MAX_ITEMS)
							break;
						result[pair.Key] = ToScript(pair.Value, depth, path);
					}
					return result;
				}

				if (value is System.Collections.IEnumerable enumerable) {
					var list = new List<object>();
					foreach (var item in enumerable) {
						if (list.Count >= MAX_ITEMS)
							break;
						list.Add(ToScript(item, depth + 1, path));
					}
					return list;
				}

				if (value is UnityEngine.Object unityObject)
					return new Dictionary<string, object> {
						["name"]       = unityObject ? unityObject.name : null,
						["instanceId"] = unityObject.GetId(),
					};

				return isReference && depth >= MAX_DEPTH
					? null
					: SnapshotReflective(value, depth, path);
			} finally {
				if (isReference)
					path.Remove(value);
			}
		}

		/// <summary>The readable properties declared by a converter (methods and events cannot cross the JSON transport).</summary>
		private object SnapshotInstance(IScriptingTypeConverter converter, object instance, int depth, HashSet<object> path) {
			var result = new Dictionary<string, object>(converter.Bindings.Count);
			foreach (var binding in converter.Bindings) {
				if (binding is not IScriptingTypeProperty property)
					continue;
				var name = binding.Name.Resolve(NameResolver.camelCaseStyle);
				try {
					result[name] = ToScript(property.Getter(this, instance), depth + 1, path);
				} catch (Exception e) {
					if (_warned.Add($"{converter.HandledType.Name}.{name}"))
						UnityEngine.Debug.LogWarning($"{converter.HandledType.Name}.{name}: {e.Message}");
					result[name] = null;
				}
			}
			return result;
		}

		/// <summary>Jint's <c>BuildReflective</c>: public readable properties (value types: public fields only).</summary>
		private object SnapshotReflective(object instance, int depth, HashSet<object> path) {
			var result = new Dictionary<string, object>();
			var type   = instance.GetType();
			const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;

			foreach (var field in type.GetFields(flags))
				try { result[new NameResolver(field.Name).Resolve(NameResolver.camelCaseStyle)] = ToScript(field.GetValue(instance), depth + 1, path); } catch { /* skipped */ }

			// A struct's properties are derived values (Vector3.normalized -> Vector3 -> ...): never walked.
			if (type.IsValueType)
				return result;

			foreach (var prop in type.GetProperties(flags)) {
				if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
					continue;
				try { result[new NameResolver(prop.Name).Resolve(NameResolver.camelCaseStyle)] = ToScript(prop.GetValue(instance), depth + 1, path); } catch { /* skipped */ }
			}
			return result;
		}

		private sealed class ReferenceComparer : IEqualityComparer<object> {
			public static readonly ReferenceComparer Instance = new();
			public new bool Equals(object x, object y) => ReferenceEquals(x, y);
			public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
		}

		/// <summary>
		/// Converts a script value back to a C# object of <paramref name="targetType"/>
		/// using the converter's <see cref="IScriptingTypeConverter.Constructor"/> and
		/// <see cref="IScriptingTypeConverter.Default"/>.
		/// </summary>
		public object FromScript(object scriptValue, Type targetType) {
			var converter = ResolveExactConverter(targetType);
			// Already the right type — pass through
			if (scriptValue != null && targetType.IsInstanceOfType(scriptValue))
				return scriptValue;

			// No converter → fall back to Convert.ChangeType
			if (converter == null) {
				if (scriptValue == null)
					return null;
				try { return Convert.ChangeType(scriptValue, targetType); } catch { return scriptValue; }
			}

			// null → default
			if (scriptValue == null)
				return ResolveDefault(converter.Default, this);

			// No constructor declared → default
			if (converter.Constructor == null)
				return ResolveDefault(converter.Default, this);

			// Build constructor args from the script value
			object[] args;
			if (scriptValue is Newtonsoft.Json.Linq.JObject jsObj) {
				args = ExtractObjectArgs(jsObj, converter);
			} else if (scriptValue is IDictionary<string, object> map) {
				args = ExtractObjectArgs(map, converter);
			} else if (scriptValue is object[] arr) {
				args = arr;
			} else {
				args = new[] { scriptValue };
			}

			try {
				return converter.Constructor(this, args);
			} catch {
				return ResolveDefault(converter.Default, this);
			}
		}

		/// <summary>
		/// Resolves the converter whose handled type is exactly <paramref name="targetType"/>.
		/// </summary>
		private IScriptingTypeConverter ResolveExactConverter(Type targetType) {
			if (_api == null)
				return null;

			if (_exactConverters.TryGetValue(targetType, out var cached))
				return cached;

			var converters = _api.Converters;
			for (var i = 0; i < converters.Count; i++) {
				if (converters[i].HandledType != targetType)
					continue;
				_exactConverters[targetType] = converters[i];
				return converters[i];
			}

			return null;
		}

		/// <summary>
		/// Synchronously resolves an <see cref="IScriptingTypeDefaultDefinition"/>.
		/// Prefers <see cref="IScriptingTypeProperty.Getter"/>, then
		/// <see cref="IScriptingTypeSyncMethod.Handler"/> (called with no args),
		/// then blocks on <see cref="IScriptingTypeAsyncMethod.Handler"/>.
		/// Returns <c>null</c> if <paramref name="def"/> is null.
		/// </summary>
		private static object ResolveDefault(IScriptingTypeDefaultDefinition def, IScriptingContext ctx)
			=> def switch {
				null                             => null,
				IScriptingTypeProperty property  => property.Getter(ctx, null),
				IScriptingTypeSyncMethod method  => method.Handler(ctx, null, Array.Empty<object>()),
				IScriptingTypeAsyncMethod method => UnwrapCompleted(method.Handler(ctx, null, Array.Empty<object>())),
				_                                => throw new ArgumentOutOfRangeException(nameof(def), def, null)
			};

		/// <summary>Lit le résultat d'une valeur async si elle est déjà terminée (ne bloque jamais).</summary>
		private static object UnwrapCompleted(object value) {
			var task = V8Value.ToTask(value);
			if (task == null)
				return value;
			if (!task.IsCompletedSuccessfully)
				return null;
			var type = task.GetType();
			if (!type.IsGenericType)
				return null;
			try {
				return type.GetProperty("Result")?.GetValue(task);
			} catch {
				return null;
			}
		}

		/// <summary>
		/// Extracts property values from a JSON object in the order the property
		/// bindings are declared on the converter.
		/// Missing or null properties are returned as <c>null</c> args.
		/// </summary>
		private static object[] ExtractObjectArgs(Newtonsoft.Json.Linq.JObject jsObj, IScriptingTypeConverter converter) {
			var props = converter.Bindings
				.OfType<IScriptingTypeBindingPropertyDefinition>()
				.ToArray();
			var args = new object[props.Length];
			for (var i = 0; i < props.Length; i++) {
				var name  = props[i].Name.Resolve(NameResolver.camelCaseStyle);
				var token = jsObj[name];
				args[i] = token == null || token.Type == Newtonsoft.Json.Linq.JTokenType.Null
					? null
					: token.ToObject<object>();
			}
			return args;
		}

		/// <summary>
		/// Extracts property values from a .NET object (the V8 transport hands structured values as
		/// string-keyed dictionaries) in the order the property bindings are declared on the converter.
		/// Missing or null properties are returned as <c>null</c> args.
		/// </summary>
		private static object[] ExtractObjectArgs(IDictionary<string, object> map, IScriptingTypeConverter converter) {
			var props = converter.Bindings
				.OfType<IScriptingTypeBindingPropertyDefinition>()
				.ToArray();
			var args = new object[props.Length];
			for (var i = 0; i < props.Length; i++) {
				var name = props[i].Name.Resolve(NameResolver.camelCaseStyle);
				args[i] = map.TryGetValue(name, out var value)
					? value
					: null;
			}
			return args;
		}
	}
}
