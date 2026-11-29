// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: MIT
// Licensed under MIT. See https://opensource.org/license/mit.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LibDmd;
using LibDmd.Converter;
using LibDmd.Output;
using LibDmd.Output.NativeWindow;
using NLog;
using VisualPinball.Unity;
using VisualPinball.Plugins;
using Logger = NLog.Logger;

namespace VisualPinball.Engine.DMD.Unity
{
	/// <summary>
	/// Owns a LibDmd <see cref="RenderGraph"/> and drives it from a dedicated worker thread.
	/// </summary>
	/// <remarks>
	/// Frames arrive from Unity's main thread (the gamelogic engine marshals them there) via
	/// <see cref="Push"/>, which only copies the bytes into a reused hand-off buffer and signals
	/// the worker. The worker thread then pushes into the source, so the graph — created with
	/// <c>runOnMainThread: true</c>, i.e. it runs synchronously on whatever thread calls the
	/// source — executes colorization (Serum/VNI) and hardware output (ZeDMD) entirely OFF the
	/// Unity main thread. Destinations that must touch Unity (the in-scene texture) or the OS UI
	/// thread (a host-pumped native window) re-marshal back to the main thread themselves:
	/// the in-scene destination via its own frame pump, the host-pumped window via <see cref="PumpMainThread"/>.
	/// </remarks>
	internal sealed class DmdPipeline : IManagedDmdPipeline
	{
		private readonly DisplayConfig _display;
		private readonly VpeGleSource _source;
		private readonly DmdSourceColor _color;
		private readonly List<IDestination> _destinations;
		private readonly RenderGraph _renderGraph;
		private readonly IDisposable _renderer;
		private readonly INativeDmdWindow _hostPumpedWindow;

		// Worker-thread hand-off. _pending is written by the main thread and swapped into _work by
		// the worker; both grow once to the frame size and are then reused (no per-frame allocation
		// on the hand-off hop). Latest-frame-wins: if the worker falls behind, intermediate frames
		// are dropped, which is correct for a DMD.
		private readonly object _gate = new object();
		private readonly AutoResetEvent _signal = new AutoResetEvent(false);
		private readonly Thread _worker;
		private byte[] _pending;
		private byte[] _work;
		private int _pendingLength;
		private DisplayFrameFormat _pendingFormat;
		private bool _hasPending;
		private bool _clearRequested;
		private volatile bool _running = true;
		private readonly TaskCompletionSource<bool> _stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly SynchronizationContext _owner = SynchronizationContext.Current;
		private bool _disposed;

		private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
		// per pipeline, so one failing display doesn't use up another one's first errors
		private readonly LogThrottle _frameFailureThrottle = new LogThrottle(3, TimeSpan.FromSeconds(30));
		private readonly LogThrottle _renderGraphErrorThrottle = new LogThrottle(3, TimeSpan.FromSeconds(30));

		public DmdPipeline(DisplayConfig display, List<IDestination> destinations, AbstractConverter converter, bool flipHorizontally, DmdSourceColor color)
		{
			_display = display;
			_destinations = destinations;
			_color = color;
			_source = VpeGleSource.Create(display, converter != null, color);
			_renderGraph = new RenderGraph(new UndisposedReferences(), runOnMainThread: true) {
				Name = $"VPE DMD ({display.Id})",
				Source = _source,
				Destinations = destinations,
				Converter = converter,
				FlipHorizontally = display.FlipX ^ flipHorizontally,
			};
			_renderer = _renderGraph.Init().StartRendering(null, exception => {
				if (_renderGraphErrorThrottle.ShouldLog(out var suppressed)) {
					Logger.Warn(exception, "[DMD] RenderGraph reported an error ({Suppressed} suppressed).", suppressed);
				}
			});

			foreach (var destination in destinations) {
				if (destination is INativeDmdWindow window && window.RequiresHostPump) {
					_hostPumpedWindow = window;
					break;
				}
			}

			_worker = new Thread(WorkerLoop) {
				IsBackground = true,
				Name = $"VPE DMD ({display.Id})"
			};
			_worker.Start();
		}

		public bool Matches(DisplayConfig display)
		{
			return string.Equals(_display.Id, display.Id, StringComparison.OrdinalIgnoreCase)
				&& _display.Width == display.Width
				&& _display.Height == display.Height
				&& _display.FlipX == display.FlipX;
		}

		public bool Matches(string displayId, int width, int height, DisplayEncoding encoding)
		{
			return string.Equals(_display.Id, displayId, StringComparison.OrdinalIgnoreCase)
				&& _display.Width == width && _display.Height == height
				&& VpeGleSource.ColorOf(GamelogicPluginResources.ToLegacy(encoding)) == _color;
		}

		/// <summary>Whether the source was built for frames of this format: gray, RGB or RGB565.</summary>
		public bool Accepts(DisplayFrameFormat format) => VpeGleSource.ColorOf(format) == _color;

		/// <summary>Called on the Unity main thread. Copies the frame and signals the worker.</summary>
		public void Push(DisplayFrameData frame)
		{
			if (frame?.Data == null) {
				return;
			}

			// a short frame would be read past its end further down the graph
			int length = _display.Width * _display.Height * VpeGleSource.BytesPerDot(frame.Format);
			if (frame.Data.Length < length) {
				return;
			}

			lock (_gate) {
				if (_pending == null || _pending.Length < length) {
					_pending = new byte[length];
				}
				Buffer.BlockCopy(frame.Data, 0, _pending, 0, length);
				_pendingLength = length;
				_pendingFormat = frame.Format;
				_hasPending = true;
			}
			_signal.Set();
		}

		public void Push(in PluginDisplayFrame frame)
		{
			int rowBytes = frame.Width * PluginDisplayFrame.BytesPerPixel(frame.Encoding);
			int length = checked(rowBytes * frame.Height);
			lock (_gate) {
				if (!_running) return;
				if (_pending == null || _pending.Length < length) _pending = new byte[length];
				for (int row = 0; row < frame.Height; row++) frame.Pixels.Span.Slice(row * frame.Stride, rowBytes).CopyTo(_pending.AsSpan(row * rowBytes, rowBytes));
				_pendingLength = length; _pendingFormat = GamelogicPluginResources.ToLegacy(frame.Encoding); _hasPending = true;
			}
			_signal.Set();
		}
		public void Clear()
		{
			lock (_gate) {
				_clearRequested = true;
			}
			_signal.Set();
		}

		/// <summary>Drives a host-pumped native window from the Unity main thread. No-op otherwise.</summary>
		public void PumpMainThread()
		{
			_hostPumpedWindow?.Pump();
		}

		public void ApplySettings(DmdBridgeSettings settings)
		{
			foreach (var destination in _destinations) {
				if (destination is INativeDmdWindow window) {
					window.ConfigureWindow(NativeWindowDestinationFactory.CreateLayout(settings));
					window.ConfigureStyle(NativeWindowDestinationFactory.CreateStyle(settings));
				}
			}
		}

		/// <summary>
		/// Keeps the native windows above the player's window where they lie over it, wherever they were moved, and gives the
		/// others the stacking set for them.
		/// </summary>
		public void RestackNativeWindows(bool stayOnTop)
		{
			foreach (var destination in _destinations) {
				if (destination is INativeDmdWindow window && !window.IsMovingOrSizing) {
					int left = window.WindowLeft, top = window.WindowTop, width = window.WindowWidth, height = window.WindowHeight;
					bool onTop = PlayerWindow.OnTop(stayOnTop, left, top, width, height);
					if (window.WindowStayOnTop != onTop) window.ConfigureWindow(new DmdWindowLayout(left, top, width, height, onTop));
				}
			}
		}

		public bool TryReadNativeWindowLayout(out int left, out int top, out int width, out int height, out bool stayOnTop, out bool isMovingOrSizing)
		{
			foreach (var destination in _destinations) {
				if (destination is INativeDmdWindow window) {
					left = window.WindowLeft;
					top = window.WindowTop;
					width = window.WindowWidth;
					height = window.WindowHeight;
					stayOnTop = window.WindowStayOnTop;
					isMovingOrSizing = window.IsMovingOrSizing;
					return true;
				}
			}

			left = 0;
			top = 0;
			width = 0;
			height = 0;
			stayOnTop = false;
			isMovingOrSizing = false;
			return false;
		}

		private void WorkerLoop()
		{
			try {
				while (_running) {
					_signal.WaitOne();

					while (_running) {
						bool doClear;
						bool doFrame;
						DisplayFrameFormat format = default;
						int length = 0;

						lock (_gate) {
							doClear = _clearRequested;
							_clearRequested = false;

							doFrame = _hasPending;
							_hasPending = false;
							if (doFrame) {
								// Swap the just-written buffer in; the old work buffer becomes the next
								// pending slot. No allocation, no copy held under the lock beyond the swap.
								var swap = _work;
								_work = _pending;
								_pending = swap;
								format = _pendingFormat;
								length = _pendingLength;
							}
						}

						if (!_running) {
							return;
						}

						try {
							if (doClear) {
								_renderGraph.ClearDisplay();
							}
							if (doFrame) {
								_source.Push(format, _work, length);
							}
						} catch (Exception exception) {
							// runs per frame on the worker: a broken device would otherwise flood the log
							if (_frameFailureThrottle.ShouldLog(out var suppressed)) {
								Logger.Warn(exception, "[DMD] DMD worker failed to render a frame for {Display} ({Suppressed} suppressed).", _display.Id, suppressed);
							}
						}

						if (!doClear && !doFrame) {
							break;
						}
					}
				}
			} finally { _stopped.TrySetResult(true); }
		}

		public Task StopWorkerAsync()
		{
			if (_disposed) return Task.CompletedTask;
			_running = false; _signal.Set(); return _stopped.Task;
		}
		public void Dispose()
		{
			if (_disposed) return;
			_running = false;
			_signal.Set();
			if (_worker != null && _worker.IsAlive && !_worker.Join(TimeSpan.FromSeconds(1))) {
				Logger.Warn("[DMD] Waiting for the native worker before releasing its graph.");
				if (_owner != null) _stopped.Task.ContinueWith(_ => _owner.Post(__ => Dispose(), null), TaskScheduler.Default);
				return;
			}
			_disposed = true;
			_renderer?.Dispose();
			_renderGraph?.Dispose();
			_signal.Dispose();
		}
	}
}
