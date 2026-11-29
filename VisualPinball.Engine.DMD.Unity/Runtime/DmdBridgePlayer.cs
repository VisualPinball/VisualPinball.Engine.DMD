// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: MIT
// Licensed under MIT. See https://opensource.org/license/mit.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Threading;
using LibDmd;
using LibDmd.Common;
using LibDmd.Converter;
using LibDmd.Converter.Serum;
using LibDmd.Converter.Vni;
using LibDmd.Input;
using LibDmd.Output;
using LibDmd.Output.Pin2Dmd;
using LibDmd.Output.PinDmd1;
using LibDmd.Output.PinDmd2;
using LibDmd.Output.PinDmd3;
using LibDmd.Output.Pixelcade;
using LibDmd.Output.ZeDMD;
using NLog;
using UnityEngine;
using UnityEngine.Serialization;
using VisualPinball.Unity;
using VisualPinball.Plugins;
using Logger = NLog.Logger;

namespace VisualPinball.Engine.DMD.Unity
{
	/// <summary>
	/// Bridges VPE gamelogic display events into LibDmd's RenderGraph.
	/// </summary>
	[AddComponentMenu("Pinball/DMD/DMD Bridge Player")]
	public class DmdBridgePlayer : MonoBehaviour, IDiagnosticsSource
	{
		[Header("Source")]
		[SerializeField] private string _targetDisplayId = "dmd0";

		[Header("Config")]
		[SerializeField] private string _dmdDeviceIniPath = "DmdDevice.ini";
		[SerializeField] private bool _reloadIniOnChange = true;

		[Header("Real Hardware")]
		[SerializeField] private bool _enableZeDmd;
		[SerializeField] private string _zeDmdPort;
		[SerializeField] [Range(0, 15)] private int _zeDmdBrightness = 8;
		[SerializeField] private bool _zeDmdDebug;
		[SerializeField] private bool _enablePinDmd3;
		[SerializeField] private string _pinDmd3Port;
		[SerializeField] private bool _enablePixelcade;
		[SerializeField] private string _pixelcadePort;
		[SerializeField] private ColorMatrix _pixelcadeColorMatrix = ColorMatrix.Rgb;
		[SerializeField] private bool _enablePin2Dmd;
		[SerializeField] private int _pin2DmdOutputDelay = 25;
		[SerializeField] private bool _enablePinDmd1;
		[SerializeField] private bool _enablePinDmd2;

		[Header("Native Window")]
		[SerializeField] private bool _enableNativeWindow;

		[Header("In-Scene Display")]
		[SerializeField] private bool _enableInSceneDisplay = true;

		[Header("Colorization")]
		[FormerlySerializedAs("_enableSerum")]
		[SerializeField] private bool _enableColorization;
		[SerializeField] private string _altColorPath;
		[SerializeField] private string _romName;
		[SerializeField] private ScalerMode _colorizationScalerMode = ScalerMode.None;
		[SerializeField] private string _vniKey;

		[Header("Resolved Colorization")]
		[SerializeField] private string _resolvedAltColorPath;
		[SerializeField] private string _resolvedRomName;
		[SerializeField] private string _resolvedConverter;

		[Header("Native Window Layout")]
		[SerializeField] private int _nativeWindowLeft = 100;
		[SerializeField] private int _nativeWindowTop = 100;
		[SerializeField] private int _nativeWindowWidth = 512;
		[SerializeField] private int _nativeWindowHeight = 128;
		[SerializeField] private bool _nativeWindowStayOnTop;

		[Header("DMD Shader")]
		[SerializeField] [Range(0.05f, 1.5f)] private float _dotSize = 0.92f;
		[SerializeField] [Range(0.0f, 1.0f)] private float _dotRounding = 1.0f;
		[SerializeField] [Range(0.0f, 1.0f)] private float _dotSharpness = 0.8f;
		[SerializeField] private Color _unlitDot = Color.black;
		[SerializeField] [Range(0.0f, 4.0f)] private float _brightness = 0.95f;
		[SerializeField] [Range(0.0f, 4.0f)] private float _dotGlow;
		[SerializeField] [Range(0.0f, 4.0f)] private float _backGlow;
		[SerializeField] [Range(0.1f, 4.0f)] private float _gamma = 1.0f;
		[SerializeField] private Color _glassColor = Color.black;
		[SerializeField] [Range(0.0f, 4.0f)] private float _glassLighting;

		private Player _player;
		private IGamelogicEngine _gamelogicEngine;
		private bool _managed;
		// whether the frames are RGB rather than gray, which decides the pipeline's source
		private DmdSourceColor _sourceColor;
		private bool _shutdown;
		private GameObject _managedScene;
		private Func<IDestination> _presentationDestination;
		private OwnerScheduler _ownerScheduler;
		private Task _shutdownTask;
		private ManagedDmdInput _managedInput;
		private DmdPipeline _pipeline;
		private DisplayConfig _currentDisplay;
		private DmdBridgeSettings _settings;
		private DmdBridgeSettings _appliedSettings;
		private DmdBridgeSettings _lastFallbackSettings;
		/// <summary>The stacking set on the component over the INI's, until the INI changes; null while the INI's holds.</summary>
		private bool? _stayOnTopOverride;
		private DateTime _appliedConfigWriteTimeUtc;
		private string _appliedConfigPath;
		private bool _missingDisplayWarningLogged;
		private bool _nativeWindowWarningLogged;
		private bool _missingConfigWarningLogged;
		private float _nextNativeWindowLayoutSyncTime;
		private float _nextRestackTime;
		private float _suppressNativeWindowLayoutSyncUntil;
		private bool _defaultAltColorPathResolved;
		private string _defaultAltColorPath;
		private float _nextSettingsCheckTime;

		// kept for diagnostics
		private const string ColorizationNotResolved = "not resolved yet";
		private string _colorization = ColorizationNotResolved;
		private string _serumLibraryVersion;
		private string _destinationNames = "";
		private string[] _destinations = Array.Empty<string>();

		private const float SettingsCheckInterval = 0.25f;

		private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

		private IEnumerator Start()
		{
			if (_managed || PlayerIntegrationMode.HostManaged) yield break;
			_player = GetComponent<Player>();
			if (_player == null) {
				Logger.Warn("[DMD] DmdBridgePlayer must be attached to the same GameObject as Player.");
				yield break;
			}

			for (var i = 0; i < 120 && _player.GamelogicEngine == null; i++) {
				yield return null;
			}

			_gamelogicEngine = _player.GamelogicEngine;
			if (_gamelogicEngine == null) {
				Logger.Warn("[DMD] No gamelogic engine is available; DMD bridge disabled.");
				yield break;
			}

			_settings = LoadSettings();
			_gamelogicEngine.OnDisplaysRequested += HandleDisplaysRequested;
			_gamelogicEngine.OnDisplayClear += HandleDisplayClear;
			_gamelogicEngine.OnDisplayUpdateFrame += HandleDisplayUpdateFrame;
			Logger.Info("[DMD] Bridge connected to the display events of {Engine}.", _gamelogicEngine.Name);
			PublishDiagnostics();
		}

		/// <summary>Configures direct resource input; automatic GLE subscriptions and INI polling stay inactive.</summary>
		public void ConfigureManaged(DmdBridgeSettings settings, GameObject scene, Func<IDestination> presentationDestination, OwnerScheduler ownerScheduler, Func<long, bool> sourceIsCurrent = null)
		{
			if (_pipeline != null) throw new InvalidOperationException("Configure the DMD bridge before starting its pipeline.");
			_managed = true; _settings = settings.Clone(); _managedScene = scene; _presentationDestination = presentationDestination; _ownerScheduler = ownerScheduler;
			_managedInput = new ManagedDmdInput(ownerScheduler, (displayId, width, height, encoding) => {
				EnsurePipeline(new DisplayConfig(displayId, width, height), force: true, color: VpeGleSource.ColorOf(GamelogicPluginResources.ToLegacy(encoding)));
				return _pipeline;
			}, sourceIsCurrent, error => Logger.Warn(error, "[DMD] Could not replace the display graph; the next frame will retry."));
		}
		public void FeedFrame(in PluginDisplayFrame frame, string displayId)
		{
			if (!_managed || _shutdown) return;
			_managedInput.Feed(frame, displayId);
		}
		private void OnDestroy() => Shutdown();
		public Task ShutdownCompletion => _shutdownTask ?? Task.CompletedTask;
		public async Task ShutdownAsync(CancellationToken cancellation = default)
		{
			_shutdownTask ??= ShutdownManagedAsync();
			if (await Task.WhenAny(_shutdownTask, Task.Delay(Timeout.Infinite, cancellation)) != _shutdownTask) {
				Shutdown(); // Deferred graph disposal never races the worker.
				throw new OperationCanceledException(cancellation);
			}
			await _shutdownTask;
		}
		private async Task ShutdownManagedAsync()
		{
			_shutdown = true; enabled = false;
			if (_managedInput != null) {
				await _managedInput.ShutdownAsync().ConfigureAwait(false);
				await _ownerScheduler.Switch();
				_pipeline = null;
				return;
			}
			if (_ownerScheduler != null) await _ownerScheduler.Switch();
			var pipeline = _pipeline;
			if (pipeline != null) await pipeline.StopWorkerAsync().ConfigureAwait(false);
			if (_ownerScheduler != null) await _ownerScheduler.Switch();
			pipeline?.Dispose(); _pipeline = null;
		}
		public void Shutdown()
		{
			if (_managed) {
				_shutdownTask ??= ShutdownManagedAsync();
				if (!_shutdownTask.IsCompleted && (_ownerScheduler == null || _ownerScheduler.IsOwner)) {
					// The stop resumes on the owner scheduler, which nothing pumps once the host tears down (the editor leaving
					// play mode, the plugin shutdown deadline passing). Release the graph now, or its native window, and the
					// thread behind it, outlive the game and hold up the editor's next domain reload.
					_managedInput?.ReleaseNow();
					_pipeline = null;
				}
				return;
			}
			if (_shutdown) { _pipeline?.Dispose(); return; }
			_shutdown = true; enabled = false;
			if (!_managed) RequestSourceFrameFormat(DisplayFrameFormat.Dmd8);

			if (_gamelogicEngine != null) {
				_gamelogicEngine.OnDisplaysRequested -= HandleDisplaysRequested;
				_gamelogicEngine.OnDisplayClear -= HandleDisplayClear;
				_gamelogicEngine.OnDisplayUpdateFrame -= HandleDisplayUpdateFrame;
			}

			_pipeline?.Dispose();
			_pipeline = null;
		}

		private void Update()
		{
			// Drives a host-pumped native window (macOS/SDL) on the main thread; no-op on the
			// self-driven Windows backend. Must run every frame.
			var pipeline = _managed ? _managedInput?.Pipeline as DmdPipeline : _pipeline;
			pipeline?.PumpMainThread();
			if (pipeline != null && Time.unscaledTime >= _nextRestackTime) {
				_nextRestackTime = Time.unscaledTime + SettingsCheckInterval;
				pipeline.RestackNativeWindows(_settings?.NativeWindowStayOnTop ?? false);
			}
			if (_managed || PlayerIntegrationMode.HostManaged) return;

			// Settings (component fields + DmdDevice.ini) change rarely; checking ~4x/sec keeps the
			// per-frame INI File.Exists/GetLastWriteTime stat off the hot path.
			if (Time.unscaledTime >= _nextSettingsCheckTime) {
				_nextSettingsCheckTime = Time.unscaledTime + SettingsCheckInterval;
				ApplySettingsChanges();
			}

			SyncNativeWindowLayout();
		}

		private void ApplySettingsChanges()
		{
			var currentSettings = LoadSettings();
			var settingsChanged = _settings == null || !_settings.Equals(currentSettings);
			if (settingsChanged) {
				_settings = currentSettings;
			}

			if (_currentDisplay == null || !settingsChanged) {
				return;
			}

			if (!PipelineSettingsChanged()) {
				_pipeline?.ApplySettings(_settings);
				CaptureAppliedSettings();
				_suppressNativeWindowLayoutSyncUntil = Time.unscaledTime + 0.35f;
				return;
			}

			EnsurePipeline(_currentDisplay, force: true);
		}

		private void HandleDisplaysRequested(object sender, RequestedDisplays requestedDisplays)
		{
			foreach (var display in requestedDisplays.Displays) {
				if (!IsTargetDisplay(display.Id)) {
					continue;
				}

				EnsurePipeline(display);
				_pipeline?.Clear();
				return;
			}
		}

		private void HandleDisplayClear(object sender, string id)
		{
			if (IsTargetDisplay(id)) {
				_pipeline?.Clear();
			}
		}

		private void HandleDisplayUpdateFrame(object sender, DisplayFrameData frame)
		{
			if (!IsTargetDisplay(frame.Id)) {
				return;
			}

			if (_pipeline == null) {
				if (_currentDisplay == null) {
					if (TryInferDisplayConfig(frame, out var inferredDisplay)) {
						Logger.Info("[DMD] Inferred display {DisplayId} as {Width}x{Height} from the frame stream.", inferredDisplay.Id, inferredDisplay.Width, inferredDisplay.Height);
						EnsurePipeline(inferredDisplay, color: VpeGleSource.ColorOf(frame.Format));
					} else if (!_missingDisplayWarningLogged) {
						Logger.Warn("[DMD] Got a frame for {DisplayId} before its dimensions were requested, and could not infer them from {Length} byte(s).", frame.Id, frame.Data?.Length ?? 0);
						_missingDisplayWarningLogged = true;
					}
				}

				if (_pipeline == null) {
					return;
				}
			}

			// the source carries gray, RGB or RGB565 frames, see VpeGleSource.Create(); a short frame
			// is dropped before it can rebuild a working pipeline
			if (frame.Data == null || frame.Data.Length < _currentDisplay.Width * _currentDisplay.Height * VpeGleSource.BytesPerDot(frame.Format)) {
				return;
			}
			if (!_pipeline.Accepts(frame.Format)) {
				EnsurePipeline(_currentDisplay, force: true, color: VpeGleSource.ColorOf(frame.Format));
				if (_pipeline == null) {
					return;
				}
			}

			_pipeline.Push(frame);
		}

		private bool IsTargetDisplay(string id)
		{
			var targetDisplayId = _settings?.TargetDisplayId ?? _targetDisplayId;
			return string.IsNullOrWhiteSpace(targetDisplayId)
				? id != null && id.StartsWith("dmd", StringComparison.OrdinalIgnoreCase)
				: string.Equals(id, targetDisplayId, StringComparison.OrdinalIgnoreCase);
		}

		private static bool TryInferDisplayConfig(DisplayFrameData frame, out DisplayConfig display)
		{
			display = null;
			if (frame?.Data == null) {
				return false;
			}

			var bytesPerDot = VpeGleSource.BytesPerDot(frame.Format);
			var pixelCount = frame.Data.Length / bytesPerDot;
			if (frame.Data.Length % bytesPerDot != 0) {
				return false;
			}

			if (!TryInferDimensions(pixelCount, out var width, out var height)) {
				return false;
			}

			display = new DisplayConfig(frame.Id, width, height);
			return true;
		}

		private static bool TryInferDimensions(int pixelCount, out int width, out int height)
		{
			switch (pixelCount) {
				case 128 * 16:
					width = 128;
					height = 16;
					return true;
				case 128 * 32:
					width = 128;
					height = 32;
					return true;
				case 192 * 64:
					width = 192;
					height = 64;
					return true;
				case 256 * 64:
					width = 256;
					height = 64;
					return true;
				default:
					width = 0;
					height = 0;
					return false;
			}
		}

		private void EnsurePipeline(DisplayConfig display, bool force = false, DmdSourceColor? color = null)
		{
			_currentDisplay = display;
			// without a frame to go by, keep the format the last pipeline was built for
			_sourceColor = color ?? _sourceColor;
			if (!force && _pipeline != null && _pipeline.Matches(display) && _pipeline.Accepts(FormatOf(_sourceColor))) {
				return;
			}

			_pipeline?.Dispose();
			_pipeline = null; // A failed replacement must not leave the old, disposed graph reachable.
			CaptureAppliedSettings();
			var destinations = CreateDestinations(display);
			_destinations = DestinationNames(destinations);
			_destinationNames = string.Join(", ", _destinations);
			if (destinations.Count == 0) {
				Logger.Warn("[DMD] No DMD destinations are available, the bridge will ignore frames.");
				_pipeline = null;
				PublishDiagnostics();
				return;
			}

			// colorizers take gray frames: frames that come in color pass through, and the producer keeps its format
			AbstractConverter converter = null;
			if (_sourceColor == DmdSourceColor.Gray) {
				converter = CreateConverter();
				RequestSourceFrameFormat(converter != null ? DisplayFrameFormat.Dmd4 : DisplayFrameFormat.Dmd8);
			} else {
				_colorization = "none (the game sends color)";
			}
			_resolvedConverter = converter?.Name ?? "none";
			_pipeline = new DmdPipeline(display, destinations, converter, _settings.FlipHorizontally, _sourceColor);
			Logger.Info("[DMD] Pipeline for {DisplayId} ({Width}x{Height}) created with {Count} destination(s): {Destinations:l}, colorization: {Colorization:l}.",
				display.Id, display.Width, display.Height, destinations.Count, _destinationNames, _colorization);
			PublishDiagnostics();
		}

		private static DisplayFrameFormat FormatOf(DmdSourceColor color) => color switch {
			DmdSourceColor.Rgb24 => DisplayFrameFormat.Dmd24,
			DmdSourceColor.Rgb565 => DisplayFrameFormat.Dmd565,
			_ => DisplayFrameFormat.Dmd8
		};

		private static string[] DestinationNames(List<IDestination> destinations)
		{
			var names = new List<string>(destinations.Count);
			foreach (var destination in destinations) {
				string name;
				try {
					name = destination.Name;
				} catch (Exception) {
					name = null;
				}
				names.Add(string.IsNullOrEmpty(name) ? destination.GetType().Name : name);
			}
			return names.ToArray();
		}

		private void RequestSourceFrameFormat(DisplayFrameFormat format)
		{
			if (_managed) return;
			if (_gamelogicEngine is IDisplayFrameFormatPreference frameFormatPreference) {
				frameFormatPreference.RequestDisplayFrameFormat(_settings?.TargetDisplayId ?? _targetDisplayId, format);
			}
		}

		private bool PipelineSettingsChanged()
		{
			return _settings != null && !_settings.TopologyEquals(_appliedSettings);
		}

		private void CaptureAppliedSettings()
		{
			_appliedSettings = _settings.Clone();
		}

		private List<IDestination> CreateDestinations(DisplayConfig display)
		{
			var destinations = new List<IDestination>();
			if (_presentationDestination != null) destinations.Add(_presentationDestination());

			if (_settings.EnableZeDmd) {
				try {
					var zeDmd = ZeDMD.GetInstance(_settings.ZeDmdDebug, _settings.ZeDmdBrightness, string.IsNullOrWhiteSpace(_settings.ZeDmdPort) ? null : _settings.ZeDmdPort);
					if (zeDmd.IsAvailable) {
						destinations.Add(zeDmd);
					} else {
						Logger.Warn("[DMD] ZeDMD is enabled, but no device is available.");
						zeDmd.Dispose();
					}
				} catch (Exception exception) {
					Logger.Warn(exception, "[DMD] Could not initialize ZeDMD destination.");
				}
			}

			if (_settings.EnablePinDmd3) {
				try {
					var pinDmd3 = string.IsNullOrWhiteSpace(_settings.PinDmd3Port)
						? PinDmd3.GetInstance()
						: PinDmd3.GetInstance(_settings.PinDmd3Port);
					if (pinDmd3.IsAvailable) {
						destinations.Add(pinDmd3);
					} else {
						Logger.Warn("[DMD] PinDMD3 is enabled, but no device is available.");
						pinDmd3.Dispose();
					}
				} catch (Exception exception) {
					Logger.Warn(exception, "[DMD] Could not initialize PinDMD3 destination.");
				}
			}

			if (_settings.EnablePixelcade) {
				try {
					var pixelcade = Pixelcade.GetInstance(
						string.IsNullOrWhiteSpace(_settings.PixelcadePort) ? null : _settings.PixelcadePort,
						_settings.PixelcadeColorMatrix);
					if (pixelcade.IsAvailable) {
						destinations.Add(pixelcade);
					} else {
						Logger.Warn("[DMD] Pixelcade is enabled, but no device is available.");
						pixelcade.Dispose();
					}
				} catch (Exception exception) {
					Logger.Warn(exception, "[DMD] Could not initialize Pixelcade destination.");
				}
			}

			if (_settings.EnablePin2Dmd) {
				try {
					var pin2Dmd = Pin2Dmd.GetInstance(_settings.Pin2DmdOutputDelay);
					if (pin2Dmd.IsAvailable) {
						destinations.Add(pin2Dmd);
					} else {
						Logger.Warn("[DMD] PIN2DMD is enabled, but no device is available.");
						pin2Dmd.Dispose();
					}
				} catch (Exception exception) {
					Logger.Warn(exception, "[DMD] Could not initialize PIN2DMD destination.");
				}
			}

			if (_settings.EnablePinDmd2) {
				try {
					var pinDmd2 = PinDmd2.GetInstance();
					if (pinDmd2.IsAvailable) {
						destinations.Add(pinDmd2);
					} else {
						Logger.Warn("[DMD] PinDMDv2 is enabled, but no device is available.");
						pinDmd2.Dispose();
					}
				} catch (Exception exception) {
					Logger.Warn(exception, "[DMD] Could not initialize PinDMDv2 destination.");
				}
			}

			if (_settings.EnablePinDmd1) {
				try {
					var pinDmd1 = PinDmd1.GetInstance();
					if (pinDmd1.IsAvailable) {
						destinations.Add(pinDmd1);
					} else {
						Logger.Warn("[DMD] PinDMDv1 is enabled, but no device is available.");
						pinDmd1.Dispose();
					}
				} catch (Exception exception) {
					Logger.Warn(exception, "[DMD] Could not initialize PinDMDv1 destination.");
				}
			}

			if (_settings.EnableNativeWindow) {
				var nativeWindow = NativeWindowDestinationFactory.TryCreate(display, _settings);
				if (nativeWindow != null) {
					destinations.Add(nativeWindow);
				} else if (!_nativeWindowWarningLogged) {
					Logger.Warn("[DMD] Native-window destination is enabled, but no backend is present yet.");
					_nativeWindowWarningLogged = true;
				}
			}

			if (_settings.EnableInSceneDisplay) {
				var inSceneDisplay = InSceneDmdDestination.TryCreate(display, _managedScene);
				if (inSceneDisplay != null) {
					destinations.Add(inSceneDisplay);
				}
			}

			return destinations;
		}

		private AbstractConverter CreateConverter()
		{
			_serumLibraryVersion = null;
			if (!_settings.EnableColorization) {
				Logger.Info("[DMD] Colorization disabled.");
				_colorization = "disabled";
				return null;
			}

			if (string.IsNullOrWhiteSpace(_settings.AltColorPath) || string.IsNullOrWhiteSpace(_settings.RomName)) {
				Logger.Warn("[DMD] Colorization is enabled, but the altcolor path ({AltColorPath:l}) or the ROM name ({RomName}) is missing.", _settings.AltColorPath ?? "", _settings.RomName ?? "");
				_colorization = "none (altcolor path or ROM name missing)";
				return null;
			}

			LogColorizationSearchPath(_settings.AltColorPath, _settings.RomName);

			if (HasSerumColorization(_settings.AltColorPath, _settings.RomName)) {
				try {
					var serum = new Serum(_settings.AltColorPath, _settings.RomName, _settings.ColorizationScalerMode);
					if (serum.IsLoaded) {
						_serumLibraryVersion = SerumLibraryVersion();
						_colorization = "Serum " + serum.ColorizationVersion;
						Logger.Info("[DMD] Serum {Format} colorization loaded for {RomName} (libserum {Version}).", serum.ColorizationVersion, _settings.RomName, _serumLibraryVersion ?? "unknown");
						return serum;
					}

					serum.Dispose();
					Logger.Warn("[DMD] Serum files were found for {RomName}, but no Serum colorization was loaded.", _settings.RomName);
				} catch (Exception exception) {
					Logger.Warn(exception, "[DMD] Could not initialize Serum colorization for {RomName}.", _settings.RomName);
				}
			} else {
				Logger.Info("[DMD] No Serum files found for {RomName}.", _settings.RomName);
			}

			try {
				var loader = new VniLoader(_settings.AltColorPath, _settings.RomName);
				if (!loader.FilesExist) {
					Logger.Info("[DMD] Colorization was requested, but no Serum/VNI/PAL/PAC files were found for {RomName}.", _settings.RomName);
					_colorization = "none (no colorization files found)";
					return null;
				}

				loader.Load(string.IsNullOrWhiteSpace(_settings.VniKey) ? null : _settings.VniKey);
				if (loader.Pal == null) {
					Logger.Warn("[DMD] VNI/PAL/PAC colorization was found for {RomName}, but no palette was loaded.", _settings.RomName);
					_colorization = "none (VNI/PAL/PAC found, but no palette loaded)";
					return null;
				}

				Logger.Info("[DMD] VNI/PAL/PAC colorization loaded for {RomName}.", _settings.RomName);
				_colorization = loader.Vni != null ? "VNI/PAL" : "PAL";
				return new VniColorizer(loader.Pal, loader.Vni) {
					ScalerMode = _settings.ColorizationScalerMode
				};
			} catch (Exception exception) {
				Logger.Warn(exception, "[DMD] Could not initialize VNI/PAL/PAC colorization for {RomName}.", _settings.RomName);
				_colorization = "none (VNI/PAL/PAC failed to load)";
				return null;
			}
		}

		private static string SerumLibraryVersion()
		{
			try {
				return Serum.GetVersion();
			} catch (Exception exception) {
				// only for diagnostics: the colorization itself is already loaded
				Logger.Debug(exception, "[DMD] Could not read the libserum version.");
				return null;
			}
		}

		private static bool HasSerumColorization(string altColorPath, string romName)
		{
			var gamePath = Path.Combine(altColorPath, romName);
			if (!Directory.Exists(gamePath)) {
				return false;
			}

			var altColorDir = new DirectoryInfo(gamePath);
			return PathUtil.GetLastCreatedFile(altColorDir, "cRZ") != null
				|| PathUtil.GetLastCreatedFile(altColorDir, "cROM") != null
				|| PathUtil.GetLastCreatedFile(altColorDir, "cROMc") != null;
		}

		private static void LogColorizationSearchPath(string altColorPath, string romName)
		{
			var gamePath = Path.Combine(altColorPath, romName);
			if (!Directory.Exists(gamePath)) {
				Logger.Info("[DMD] Colorization folder not found: {Path:l}", gamePath);
				return;
			}

			try {
				var files = Directory.GetFiles(gamePath);
				Logger.Info("[DMD] Looking for colorization in {Path:l} ({Count} file(s)).", gamePath, files.Length);
				foreach (var file in files) {
					var extension = Path.GetExtension(file);
					if (string.Equals(extension, ".crz", StringComparison.OrdinalIgnoreCase)
						|| string.Equals(extension, ".crom", StringComparison.OrdinalIgnoreCase)
						|| string.Equals(extension, ".cromc", StringComparison.OrdinalIgnoreCase)
						|| string.Equals(extension, ".pal", StringComparison.OrdinalIgnoreCase)
						|| string.Equals(extension, ".vni", StringComparison.OrdinalIgnoreCase)
						|| string.Equals(extension, ".pac", StringComparison.OrdinalIgnoreCase)) {
						Logger.Debug("[DMD] Colorization candidate: {File:l}", Path.GetFileName(file));
					}
				}
			} catch (Exception exception) {
				Logger.Warn(exception, "[DMD] Could not inspect colorization folder {Path:l}.", gamePath);
			}
		}

		private DmdBridgeSettings LoadSettings()
		{
			_resolvedAltColorPath = ResolveAltColorPath(_altColorPath);
			_resolvedRomName = ResolveRomName(_romName);

			var fallback = new DmdBridgeSettings {
				TargetDisplayId = _targetDisplayId,
				EnableZeDmd = _enableZeDmd,
				ZeDmdPort = _zeDmdPort,
				ZeDmdBrightness = _zeDmdBrightness,
				ZeDmdDebug = _zeDmdDebug,
				EnablePinDmd3 = _enablePinDmd3,
				PinDmd3Port = _pinDmd3Port,
				EnablePixelcade = _enablePixelcade,
				PixelcadePort = _pixelcadePort,
				PixelcadeColorMatrix = _pixelcadeColorMatrix,
				EnablePin2Dmd = _enablePin2Dmd,
				Pin2DmdOutputDelay = _pin2DmdOutputDelay,
				EnablePinDmd1 = _enablePinDmd1,
				EnablePinDmd2 = _enablePinDmd2,
				EnableNativeWindow = _enableNativeWindow,
				EnableInSceneDisplay = _enableInSceneDisplay,
				NativeWindowLeft = _nativeWindowLeft,
				NativeWindowTop = _nativeWindowTop,
				NativeWindowWidth = _nativeWindowWidth,
				NativeWindowHeight = _nativeWindowHeight,
				NativeWindowStayOnTop = _nativeWindowStayOnTop,
				DotSize = _dotSize,
				DotRounding = _dotRounding,
				DotSharpness = _dotSharpness,
				UnlitDot = _unlitDot,
				Brightness = _brightness,
				DotGlow = _dotGlow,
				BackGlow = _backGlow,
				Gamma = _gamma,
				GlassColor = _glassColor,
				GlassLighting = _glassLighting,
				EnableColorization = _enableColorization,
				AltColorPath = _resolvedAltColorPath,
				RomName = _resolvedRomName,
				ColorizationScalerMode = _colorizationScalerMode,
				VniKey = _vniKey,
				FlipHorizontally = false,
			};

			var configPath = DmdBridgeConfig.ResolveConfigPath(_dmdDeviceIniPath);
			var writeTimeUtc = File.Exists(configPath) ? File.GetLastWriteTimeUtc(configPath) : DateTime.MinValue;
			if (!File.Exists(configPath)) {
				if (!_missingConfigWarningLogged && !DmdBridgeConfig.IsDefaultConfigPath(_dmdDeviceIniPath)) {
					Logger.Info("[DMD] No DmdDevice.ini found at {Path:l}, using component settings.", configPath);
					_missingConfigWarningLogged = true;
				}
				// without the INI only the component counts, and a restored INI is read anew
				_appliedConfigPath = null;
				_appliedConfigWriteTimeUtc = default;
				_stayOnTopOverride = null;
				_lastFallbackSettings = fallback.Clone();
				return fallback;
			}

			_missingConfigWarningLogged = false;
			if (!_reloadIniOnChange && _settings != null && fallback.Equals(_lastFallbackSettings)) {
				return _settings;
			}

			if (_settings != null
				&& string.Equals(_appliedConfigPath, configPath, StringComparison.Ordinal)
				&& _appliedConfigWriteTimeUtc == writeTimeUtc
				&& fallback.Equals(_lastFallbackSettings)) {
				return _settings;
			}

			var iniChanged = !string.Equals(_appliedConfigPath, configPath, StringComparison.Ordinal) || _appliedConfigWriteTimeUtc != writeTimeUtc;
			_appliedConfigPath = configPath;
			_appliedConfigWriteTimeUtc = writeTimeUtc;
			var fallbackChanged = _lastFallbackSettings != null && !fallback.Equals(_lastFallbackSettings);
			var settings = DmdBridgeConfig.Load(configPath, fallback);
			if (iniChanged) {
				// the INI was edited since: what it says now holds, as for the rest of the presentation, unless the
				// stacking also changed on the component
				_stayOnTopOverride = null;
			}
			if (fallbackChanged) {
				_stayOnTopOverride = ApplyComponentPresentation(_lastFallbackSettings, fallback, settings, _stayOnTopOverride);
			}
			_lastFallbackSettings = fallback.Clone();
			return settings;
		}

		private string ResolveRomName(string configuredRomName)
		{
			if (!string.IsNullOrWhiteSpace(configuredRomName)) {
				return configuredRomName.Trim();
			}

			// The gamelogic engine advertises its ROM via IRomNameProvider (PinMAME implements it);
			// no reflection or component scanning required.
			if (_gamelogicEngine is IRomNameProvider romNameProvider) {
				var romName = romNameProvider.RomName?.Trim();
				if (!string.IsNullOrWhiteSpace(romName)) {
					return romName;
				}
			}

			return configuredRomName;
		}

		private string ResolveAltColorPath(string configuredAltColorPath)
		{
			if (!string.IsNullOrWhiteSpace(configuredAltColorPath)) {
				return configuredAltColorPath.Trim();
			}

			if (_defaultAltColorPathResolved) {
				return _defaultAltColorPath;
			}

			var configPath = DmdBridgeConfig.ResolveEnvConfigPath();
			if (!string.IsNullOrWhiteSpace(configPath)) {
				var altColorPath = Path.Combine(Path.GetDirectoryName(configPath), "altcolor");
				if (Directory.Exists(altColorPath)) {
					_defaultAltColorPath = altColorPath;
					_defaultAltColorPathResolved = true;
					return _defaultAltColorPath;
				}
			}

			_defaultAltColorPath = PathUtil.GetVpmFolder("altcolor", "[DMD]");
			_defaultAltColorPathResolved = true;
			return _defaultAltColorPath;
		}

		#region Diagnostics

		public string DiagnosticsSection => "DMD";

		/// <summary>
		/// The source published as the "DMD" section. The plugin sets itself here so its own
		/// settings are part of it; it describes this bridge as part of its section.
		/// </summary>
		public IDiagnosticsSource DiagnosticsOwner { get; set; }

		/// <summary>
		/// The colorization the pipeline loaded: "Serum v2", "VNI/PAL" or "PAL", "disabled", or "none (why)"; "not resolved yet"
		/// before the first pipeline.
		/// </summary>
		public string LoadedColorization => _colorization;

		/// <summary>Whether the pipeline tried to load the colorization yet, so <see cref="LoadedColorization"/> is final.</summary>
		public bool ColorizationResolved => _colorization != ColorizationNotResolved;

		/// <summary>The names of the destinations the pipeline drives, the devices that were actually found among them.</summary>
		public IReadOnlyList<string> Destinations => _destinations;

		private void PublishDiagnostics()
		{
			DiagnosticsContext.Set(DiagnosticsOwner ?? this);
		}

		public void Describe(DiagnosticsWriter writer)
		{
			writer.Add("mode", _managed ? "plugin" : "component");
			if (!_managed) {
				writer.Add("gamelogic-engine", _gamelogicEngine?.Name ?? "none");
				var configPath = _appliedConfigPath ?? DmdBridgeConfig.ResolveConfigPath(_dmdDeviceIniPath);
				writer.Add("dmddevice-ini", configPath ?? "");
				writer.Add("dmddevice-ini.exists", !string.IsNullOrEmpty(configPath) && File.Exists(configPath));
			}
			writer.Add("rom", _settings?.RomName ?? "");
			writer.Add("display", _currentDisplay != null ? $"{_currentDisplay.Id} {_currentDisplay.Width}x{_currentDisplay.Height}" : "none yet");
			writer.Add("pipeline", _pipeline != null || _managedInput?.Pipeline != null ? "running" : "none");
			writer.Add("destinations", _destinationNames);
			writer.Add("altcolor-path", _settings?.AltColorPath ?? "");
			writer.Add("colorization", _colorization);
			if (_serumLibraryVersion != null) {
				writer.Add("libserum-version", _serumLibraryVersion);
			}
			// as a plugin, the plugin writes the settings it was given
			if (_settings != null && !_managed) {
				// VniKey is redacted by AddSetting
				foreach (var field in typeof(DmdBridgeSettings).GetFields(BindingFlags.Public | BindingFlags.Instance)) {
					writer.AddSetting("setting." + field.Name, field.GetValue(_settings));
				}
			}
		}

		#endregion

		private void SyncNativeWindowLayout()
		{
			if (_pipeline == null
				|| Time.unscaledTime < _nextNativeWindowLayoutSyncTime
				|| Time.unscaledTime < _suppressNativeWindowLayoutSyncUntil) {
				return;
			}

			_nextNativeWindowLayoutSyncTime = Time.unscaledTime + 0.15f;
			// the window's stacking isn't the user's to change there, and over the player's window it's kept on top whatever
			// the setting: only where it was moved to goes back into the settings
			if (!_pipeline.TryReadNativeWindowLayout(out var left, out var top, out var width, out var height, out _, out var isMovingOrSizing)
				|| isMovingOrSizing) {
				return;
			}

			if (_nativeWindowLeft == left
				&& _nativeWindowTop == top
				&& _nativeWindowWidth == width
				&& _nativeWindowHeight == height) {
				return;
			}

			_nativeWindowLeft = left;
			_nativeWindowTop = top;
			_nativeWindowWidth = width;
			_nativeWindowHeight = height;
			CopyNativeWindowBoundsTo(_settings);
			CopyNativeWindowBoundsTo(_appliedSettings);
			CopyNativeWindowBoundsTo(_lastFallbackSettings);
		}

		// Not the stacking: that stays what the settings say, which can come from DmdDevice.ini rather than this component.
		private void CopyNativeWindowBoundsTo(DmdBridgeSettings settings)
		{
			if (settings == null) {
				return;
			}

			settings.NativeWindowLeft = _nativeWindowLeft;
			settings.NativeWindowTop = _nativeWindowTop;
			settings.NativeWindowWidth = _nativeWindowWidth;
			settings.NativeWindowHeight = _nativeWindowHeight;
		}

		/// <summary>
		/// The component's look and placement over what DmdDevice.ini says, once one of the component's settings changed.
		/// The stacking only once it was changed on the component: the window's own isn't read back into the component,
		/// so its value can still be the default under an INI's <c>stayontop</c>. Changed there, it holds through the
		/// component's other changes.
		/// </summary>
		/// <param name="stayOnTopOverride">The stacking changed on the component before, null if it wasn't</param>
		/// <returns>The stacking changed on the component so far, null if it wasn't</returns>
		internal static bool? ApplyComponentPresentation(DmdBridgeSettings previous, DmdBridgeSettings component, DmdBridgeSettings target, bool? stayOnTopOverride)
		{
			var stayOnTop = target.NativeWindowStayOnTop;
			CopyPresentationSettings(component, target);
			if (previous == null || component.NativeWindowStayOnTop != previous.NativeWindowStayOnTop) {
				return component.NativeWindowStayOnTop;
			}
			target.NativeWindowStayOnTop = stayOnTopOverride ?? stayOnTop;
			return stayOnTopOverride;
		}

		private static void CopyPresentationSettings(DmdBridgeSettings source, DmdBridgeSettings target)
		{
			target.NativeWindowLeft = source.NativeWindowLeft;
			target.NativeWindowTop = source.NativeWindowTop;
			target.NativeWindowWidth = source.NativeWindowWidth;
			target.NativeWindowHeight = source.NativeWindowHeight;
			target.NativeWindowStayOnTop = source.NativeWindowStayOnTop;
			target.DotSize = source.DotSize;
			target.DotRounding = source.DotRounding;
			target.DotSharpness = source.DotSharpness;
			target.UnlitDot = source.UnlitDot;
			target.Brightness = source.Brightness;
			target.DotGlow = source.DotGlow;
			target.BackGlow = source.BackGlow;
			target.Gamma = source.Gamma;
			target.GlassColor = source.GlassColor;
			target.GlassLighting = source.GlassLighting;
		}
	}

	public sealed class DmdBridgeSettings : IEquatable<DmdBridgeSettings>
	{
		public string TargetDisplayId;
		public bool EnableZeDmd;
		public string ZeDmdPort;
		public int ZeDmdBrightness;
		public bool ZeDmdDebug;
		public bool EnablePinDmd3;
		public string PinDmd3Port;
		public bool EnablePixelcade;
		public string PixelcadePort;
		public ColorMatrix PixelcadeColorMatrix;
		public bool EnablePin2Dmd;
		public int Pin2DmdOutputDelay;
		public bool EnablePinDmd1;
		public bool EnablePinDmd2;
		public bool EnableNativeWindow;
		public bool EnableInSceneDisplay;
		public int NativeWindowLeft;
		public int NativeWindowTop;
		public int NativeWindowWidth;
		public int NativeWindowHeight;
		public bool NativeWindowStayOnTop;
		public float DotSize;
		public float DotRounding;
		public float DotSharpness;
		public Color UnlitDot;
		public float Brightness;
		public float DotGlow;
		public float BackGlow;
		public float Gamma;
		public Color GlassColor;
		public float GlassLighting;
		public bool EnableColorization;
		public string AltColorPath;
		public string RomName;
		public ScalerMode ColorizationScalerMode;
		public string VniKey;
		public bool FlipHorizontally;

		public DmdBridgeSettings Clone()
		{
			return (DmdBridgeSettings)MemberwiseClone();
		}

		public bool Equals(DmdBridgeSettings other)
		{
			return other != null
				&& string.Equals(TargetDisplayId, other.TargetDisplayId, StringComparison.Ordinal)
				&& EnableZeDmd == other.EnableZeDmd
				&& string.Equals(ZeDmdPort, other.ZeDmdPort, StringComparison.Ordinal)
				&& ZeDmdBrightness == other.ZeDmdBrightness
				&& ZeDmdDebug == other.ZeDmdDebug
				&& EnablePinDmd3 == other.EnablePinDmd3
				&& string.Equals(PinDmd3Port, other.PinDmd3Port, StringComparison.Ordinal)
				&& EnablePixelcade == other.EnablePixelcade
				&& string.Equals(PixelcadePort, other.PixelcadePort, StringComparison.Ordinal)
				&& PixelcadeColorMatrix == other.PixelcadeColorMatrix
				&& EnablePin2Dmd == other.EnablePin2Dmd
				&& Pin2DmdOutputDelay == other.Pin2DmdOutputDelay
				&& EnablePinDmd1 == other.EnablePinDmd1
				&& EnablePinDmd2 == other.EnablePinDmd2
				&& EnableNativeWindow == other.EnableNativeWindow
				&& EnableInSceneDisplay == other.EnableInSceneDisplay
				&& NativeWindowLeft == other.NativeWindowLeft
				&& NativeWindowTop == other.NativeWindowTop
				&& NativeWindowWidth == other.NativeWindowWidth
				&& NativeWindowHeight == other.NativeWindowHeight
				&& NativeWindowStayOnTop == other.NativeWindowStayOnTop
				&& DotSize.Equals(other.DotSize)
				&& DotRounding.Equals(other.DotRounding)
				&& DotSharpness.Equals(other.DotSharpness)
				&& UnlitDot.Equals(other.UnlitDot)
				&& Brightness.Equals(other.Brightness)
				&& DotGlow.Equals(other.DotGlow)
				&& BackGlow.Equals(other.BackGlow)
				&& Gamma.Equals(other.Gamma)
				&& GlassColor.Equals(other.GlassColor)
				&& GlassLighting.Equals(other.GlassLighting)
				&& EnableColorization == other.EnableColorization
				&& string.Equals(AltColorPath, other.AltColorPath, StringComparison.Ordinal)
				&& string.Equals(RomName, other.RomName, StringComparison.Ordinal)
				&& ColorizationScalerMode == other.ColorizationScalerMode
				&& string.Equals(VniKey, other.VniKey, StringComparison.Ordinal)
				&& FlipHorizontally == other.FlipHorizontally;
		}

		public bool TopologyEquals(DmdBridgeSettings other)
		{
			return other != null
				&& string.Equals(TargetDisplayId, other.TargetDisplayId, StringComparison.Ordinal)
				&& EnableZeDmd == other.EnableZeDmd
				&& string.Equals(ZeDmdPort, other.ZeDmdPort, StringComparison.Ordinal)
				&& ZeDmdBrightness == other.ZeDmdBrightness
				&& ZeDmdDebug == other.ZeDmdDebug
				&& EnablePinDmd3 == other.EnablePinDmd3
				&& string.Equals(PinDmd3Port, other.PinDmd3Port, StringComparison.Ordinal)
				&& EnablePixelcade == other.EnablePixelcade
				&& string.Equals(PixelcadePort, other.PixelcadePort, StringComparison.Ordinal)
				&& PixelcadeColorMatrix == other.PixelcadeColorMatrix
				&& EnablePin2Dmd == other.EnablePin2Dmd
				&& Pin2DmdOutputDelay == other.Pin2DmdOutputDelay
				&& EnablePinDmd1 == other.EnablePinDmd1
				&& EnablePinDmd2 == other.EnablePinDmd2
				&& EnableNativeWindow == other.EnableNativeWindow
				&& EnableInSceneDisplay == other.EnableInSceneDisplay
				&& EnableColorization == other.EnableColorization
				&& string.Equals(AltColorPath, other.AltColorPath, StringComparison.Ordinal)
				&& string.Equals(RomName, other.RomName, StringComparison.Ordinal)
				&& ColorizationScalerMode == other.ColorizationScalerMode
				&& string.Equals(VniKey, other.VniKey, StringComparison.Ordinal)
				&& FlipHorizontally == other.FlipHorizontally;
		}
	}

	public static class DmdBridgeConfig
	{
		private const string EnvConfig = "DMDDEVICE_CONFIG";
		private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

		public static DmdBridgeSettings Load(string path, DmdBridgeSettings fallback, bool exactPath = false)
		{
			var resolvedPath = exactPath ? Path.GetFullPath(path) : ResolveConfigPath(path);
			if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath)) {
				Logger.Warn("[DMD] No DmdDevice.ini found at {Path:l}, using component settings.", resolvedPath ?? "");
				return fallback.Clone();
			}

			try {
				var ini = Parse(resolvedPath);
				var settings = fallback.Clone();
				ApplyGlobal(ini, settings);
				ApplyVirtualDmd(ini, settings);
				ApplyZeDmd(ini, settings);
				ApplyPinDmd3(ini, settings);
				ApplyPixelcade(ini, settings);
				ApplyPin2Dmd(ini, settings);
				ApplyPinDmd1(ini, settings);
				ApplyPinDmd2(ini, settings);
				ApplyGame(ini, settings, Path.GetDirectoryName(resolvedPath));
				Logger.Info("[DMD] Loaded DmdDevice.ini from {Path:l}.", resolvedPath);
				return settings;
			} catch (Exception exception) {
				Logger.Warn(exception, "[DMD] Could not load DmdDevice.ini at {Path:l}, using component settings.", resolvedPath);
				return fallback.Clone();
			}
		}

		public static string ResolveConfigPath(string path)
		{
			var envPath = ResolveEnvConfigPath();
			if (!string.IsNullOrWhiteSpace(envPath)) {
				return envPath;
			}

			if (string.IsNullOrWhiteSpace(path)) {
				path = "DmdDevice.ini";
			}

			return Path.IsPathRooted(path) ? path : Path.Combine(Application.persistentDataPath, path);
		}

		public static bool IsDefaultConfigPath(string path)
		{
			return string.IsNullOrWhiteSpace(path)
				|| string.Equals(path.Trim(), "DmdDevice.ini", StringComparison.OrdinalIgnoreCase);
		}

		public static string ResolveEnvConfigPath()
		{
			var envValue = Environment.GetEnvironmentVariable(EnvConfig);
			if (string.IsNullOrWhiteSpace(envValue)) {
				return null;
			}

			foreach (var rawPath in envValue.Split(';')) {
				var path = Unquote(rawPath);
				if (File.Exists(path)) {
					return path;
				}
			}

			return null;
		}

		/// <summary>One value of a DmdDevice.ini, or null when the file, section or key is missing. Doesn't log on success.</summary>
		public static string ReadValue(string path, string section, string key)
		{
			try {
				return File.Exists(path) && Parse(path).TryGetValue(section, out var values) ? GetString(values, key, null) : null;
			} catch (Exception exception) {
				Logger.Debug(exception, "[DMD] Could not read {Key} from {Path:l}.", key, path);
				return null;
			}
		}

		private static Dictionary<string, Dictionary<string, string>> Parse(string path)
		{
			var ini = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
			var section = string.Empty;
			ini[section] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			foreach (var rawLine in File.ReadAllLines(path)) {
				var line = StripComment(rawLine).Trim();
				if (line.Length == 0) {
					continue;
				}

				if (line[0] == '[' && line[line.Length - 1] == ']') {
					section = line.Substring(1, line.Length - 2).Trim();
					if (!ini.ContainsKey(section)) {
						ini[section] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
					}
					continue;
				}

				var separator = line.IndexOf('=');
				if (separator <= 0) {
					continue;
				}

				ini[section][line.Substring(0, separator).Trim()] = line.Substring(separator + 1).Trim();
			}

			return ini;
		}

		private static string StripComment(string line)
		{
			var quoted = false;
			for (var i = 0; i < line.Length; i++) {
				if (line[i] == '"') {
					quoted = !quoted;
				} else if (!quoted && (line[i] == ';' || line[i] == '#')) {
					return line.Substring(0, i);
				}
			}

			return line;
		}

		private static void ApplyGlobal(Dictionary<string, Dictionary<string, string>> ini, DmdBridgeSettings settings)
		{
			if (!ini.TryGetValue("global", out var global)) {
				return;
			}

			settings.FlipHorizontally = GetBool(global, "fliphorizontally", settings.FlipHorizontally);
			settings.EnableColorization = GetBool(global, "colorize", settings.EnableColorization);
			settings.ColorizationScalerMode = GetEnum(global, "vni.scalermode", settings.ColorizationScalerMode);
			settings.VniKey = GetString(global, "vni.key", settings.VniKey);
		}

		private static void ApplyVirtualDmd(Dictionary<string, Dictionary<string, string>> ini, DmdBridgeSettings settings)
		{
			if (!ini.TryGetValue("virtualdmd", out var virtualDmd)) {
				return;
			}

			settings.EnableNativeWindow = GetBool(virtualDmd, "enabled", settings.EnableNativeWindow);
			settings.NativeWindowLeft = GetInt(virtualDmd, "left", settings.NativeWindowLeft);
			settings.NativeWindowTop = GetInt(virtualDmd, "top", settings.NativeWindowTop);
			settings.NativeWindowWidth = GetInt(virtualDmd, "width", settings.NativeWindowWidth);
			settings.NativeWindowHeight = GetInt(virtualDmd, "height", settings.NativeWindowHeight);
			settings.NativeWindowStayOnTop = GetBool(virtualDmd, "stayontop", settings.NativeWindowStayOnTop);

			var styleName = GetString(virtualDmd, "style", "default");
			var stylePrefix = $"style.{styleName}.";
			settings.DotSize = GetFloat(virtualDmd, stylePrefix + "dotsize", GetFloat(virtualDmd, "dotsize", settings.DotSize));
			settings.DotRounding = GetFloat(virtualDmd, stylePrefix + "dotrounding", GetFloat(virtualDmd, "dotrounding", settings.DotRounding));
			settings.DotSharpness = GetFloat(virtualDmd, stylePrefix + "dotsharpness", GetFloat(virtualDmd, "dotsharpness", settings.DotSharpness));
			settings.UnlitDot = GetColor(virtualDmd, stylePrefix + "unlitdot", GetColor(virtualDmd, "unlitdot", settings.UnlitDot));
			settings.Brightness = GetFloat(virtualDmd, stylePrefix + "brightness", GetFloat(virtualDmd, "brightness", settings.Brightness));
			settings.DotGlow = GetFloat(virtualDmd, stylePrefix + "dotglow", GetFloat(virtualDmd, "dotglow", settings.DotGlow));
			settings.BackGlow = GetFloat(virtualDmd, stylePrefix + "backglow", GetFloat(virtualDmd, "backglow", settings.BackGlow));
			settings.Gamma = GetFloat(virtualDmd, stylePrefix + "gamma", GetFloat(virtualDmd, "gamma", settings.Gamma));
			settings.GlassColor = GetColor(virtualDmd, stylePrefix + "glass", GetColor(virtualDmd, "glass", settings.GlassColor));
			settings.GlassLighting = GetFloat(virtualDmd, stylePrefix + "glasslighting", GetFloat(virtualDmd, "glasslighting", settings.GlassLighting));
		}

		private static void ApplyZeDmd(Dictionary<string, Dictionary<string, string>> ini, DmdBridgeSettings settings)
		{
			if (!ini.TryGetValue("zedmd", out var zeDmd)) {
				return;
			}

			settings.EnableZeDmd = GetBool(zeDmd, "enabled", settings.EnableZeDmd);
			settings.ZeDmdPort = GetString(zeDmd, "port", settings.ZeDmdPort);
			settings.ZeDmdBrightness = GetInt(zeDmd, "brightness", settings.ZeDmdBrightness);
			settings.ZeDmdDebug = GetBool(zeDmd, "debug", settings.ZeDmdDebug);
		}

		private static void ApplyPinDmd3(Dictionary<string, Dictionary<string, string>> ini, DmdBridgeSettings settings)
		{
			if (!ini.TryGetValue("pindmd3", out var pinDmd3)) {
				return;
			}

			settings.EnablePinDmd3 = GetBool(pinDmd3, "enabled", settings.EnablePinDmd3);
			settings.PinDmd3Port = GetString(pinDmd3, "port", settings.PinDmd3Port);
		}

		private static void ApplyPixelcade(Dictionary<string, Dictionary<string, string>> ini, DmdBridgeSettings settings)
		{
			if (!ini.TryGetValue("pixelcade", out var pixelcade)) {
				return;
			}

			settings.EnablePixelcade = GetBool(pixelcade, "enabled", settings.EnablePixelcade);
			settings.PixelcadePort = GetString(pixelcade, "port", settings.PixelcadePort);
			// dmdext uses "matrix" for the panel channel order (rgb/rbg).
			settings.PixelcadeColorMatrix = GetEnum(pixelcade, "matrix", settings.PixelcadeColorMatrix);
		}

		private static void ApplyPin2Dmd(Dictionary<string, Dictionary<string, string>> ini, DmdBridgeSettings settings)
		{
			if (!ini.TryGetValue("pin2dmd", out var pin2Dmd)) {
				return;
			}

			settings.EnablePin2Dmd = GetBool(pin2Dmd, "enabled", settings.EnablePin2Dmd);
			settings.Pin2DmdOutputDelay = GetInt(pin2Dmd, "outputdelay", settings.Pin2DmdOutputDelay);
		}

		private static void ApplyPinDmd1(Dictionary<string, Dictionary<string, string>> ini, DmdBridgeSettings settings)
		{
			if (ini.TryGetValue("pindmd1", out var pinDmd1)) {
				settings.EnablePinDmd1 = GetBool(pinDmd1, "enabled", settings.EnablePinDmd1);
			}
		}

		private static void ApplyPinDmd2(Dictionary<string, Dictionary<string, string>> ini, DmdBridgeSettings settings)
		{
			if (ini.TryGetValue("pindmd2", out var pinDmd2)) {
				settings.EnablePinDmd2 = GetBool(pinDmd2, "enabled", settings.EnablePinDmd2);
			}
		}

		private static void ApplyGame(Dictionary<string, Dictionary<string, string>> ini, DmdBridgeSettings settings, string configDirectory)
		{
			if (string.IsNullOrWhiteSpace(settings.RomName) || !ini.TryGetValue(settings.RomName, out var game)) {
				return;
			}

			settings.EnableColorization = GetBool(game, "colorize", settings.EnableColorization);
			var altColorPath = GetString(game, "altcolor", null);
			if (!string.IsNullOrWhiteSpace(altColorPath)) {
				settings.AltColorPath = Path.IsPathRooted(altColorPath)
					? altColorPath
					: Path.GetFullPath(Path.Combine(configDirectory, altColorPath));
			}
		}

		private static string GetString(Dictionary<string, string> section, string key, string fallback)
		{
			return section.TryGetValue(key, out var value) ? Unquote(value) : fallback;
		}

		private static int GetInt(Dictionary<string, string> section, string key, int fallback)
		{
			if (!section.TryGetValue(key, out var value)) {
				return fallback;
			}

			return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
		}

		private static bool GetBool(Dictionary<string, string> section, string key, bool fallback)
		{
			if (!section.TryGetValue(key, out var value)) {
				return fallback;
			}

			switch (Unquote(value).Trim().ToLowerInvariant()) {
				case "1":
				case "yes":
				case "true":
				case "on":
					return true;
				case "0":
				case "no":
				case "false":
				case "off":
					return false;
				default:
					return fallback;
			}
		}

		private static float GetFloat(Dictionary<string, string> section, string key, float fallback)
		{
			if (!section.TryGetValue(key, out var value)) {
				return fallback;
			}

			return float.TryParse(Unquote(value), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
		}

		private static TEnum GetEnum<TEnum>(Dictionary<string, string> section, string key, TEnum fallback) where TEnum : struct
		{
			if (!section.TryGetValue(key, out var value)) {
				return fallback;
			}

			return Enum.TryParse(Unquote(value), true, out TEnum parsed) ? parsed : fallback;
		}

		private static Color GetColor(Dictionary<string, string> section, string key, Color fallback)
		{
			if (!section.TryGetValue(key, out var value)) {
				return fallback;
			}

			value = Unquote(value);
			if (string.IsNullOrWhiteSpace(value)) {
				return fallback;
			}

			if (ColorUtility.TryParseHtmlString(value, out var color)) {
				return color;
			}

			var parts = value.Split(',');
			if (parts.Length < 3) {
				return fallback;
			}

			if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var r)
				|| !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var g)
				|| !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var b)) {
				return fallback;
			}

			if (r > 1f || g > 1f || b > 1f) {
				r /= 255f;
				g /= 255f;
				b /= 255f;
			}

			return new Color(r, g, b);
		}

		private static string Unquote(string value)
		{
			value = value?.Trim();
			if (value != null && value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"') {
				return value.Substring(1, value.Length - 2);
			}

			return value;
		}
	}
}
