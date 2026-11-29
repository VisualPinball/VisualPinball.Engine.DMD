// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using VisualPinball.Engine.DMD.Unity;
using Object = UnityEngine.Object;

namespace VisualPinball.Engine.DMD.Tests
{
	public sealed class NativeWindowStackingTests
	{
		private static readonly RectInt Player = new(0, 0, 1920, 1080);

		private static bool OnTop(bool stayOnTop, RectInt window, RectInt? player)
		{
			var type = typeof(VisualPinball.Engine.DMD.Unity.DmdBridgeSettings).Assembly.GetType("VisualPinball.Engine.DMD.Unity.PlayerWindow", true);
			var method = type.GetMethod("OnTop", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(bool), typeof(RectInt), typeof(RectInt?) }, null);
			return (bool)method.Invoke(null, new object[] { stayOnTop, window, player });
		}

		[Test]
		public void ADmdOverThePlayersWindowStaysOnTopWithoutTheSetting()
		{
			Assert.That(OnTop(false, new RectInt(700, 40, 512, 128), Player), Is.True, "over the playfield");
			Assert.That(OnTop(false, new RectInt(1800, 1000, 512, 128), Player), Is.True, "partly over it");
		}

		private static DmdBridgeSettings ApplyComponent(DmdBridgeSettings previous, DmdBridgeSettings component, DmdBridgeSettings ini) => ApplyComponent(previous, component, ini, null, out _);

		private static DmdBridgeSettings ApplyComponent(DmdBridgeSettings previous, DmdBridgeSettings component, DmdBridgeSettings ini, bool? stayOnTopOverride, out bool? overrideAfter)
		{
			var method = typeof(DmdBridgePlayer).GetMethod("ApplyComponentPresentation", BindingFlags.Static | BindingFlags.NonPublic);
			overrideAfter = (bool?)method.Invoke(null, new object[] { previous, component, ini, stayOnTopOverride });
			return ini;
		}

		[Test]
		public void AnotherEditOnTheComponentKeepsTheIniStacking()
		{
			// the INI says stayontop, the component's field is still its default, and only the dot size was changed on it
			var previous = new DmdBridgeSettings { NativeWindowStayOnTop = false, DotSize = 0.9f };
			var component = new DmdBridgeSettings { NativeWindowStayOnTop = false, DotSize = 0.7f };
			var settings = ApplyComponent(previous, component, new DmdBridgeSettings { NativeWindowStayOnTop = true, DotSize = 0.9f });
			Assert.That(settings.NativeWindowStayOnTop, Is.True);
			Assert.That(settings.DotSize, Is.EqualTo(0.7f));
		}

		[Test]
		public void ChangingTheStackingOnTheComponentOverridesTheIni()
		{
			var previous = new DmdBridgeSettings { NativeWindowStayOnTop = false };
			var component = new DmdBridgeSettings { NativeWindowStayOnTop = true };
			Assert.That(ApplyComponent(previous, component, new DmdBridgeSettings { NativeWindowStayOnTop = false }).NativeWindowStayOnTop, Is.True);
		}

		[Test]
		public void TheStackingChangedOnTheComponentHoldsThroughItsOtherEdits()
		{
			// the INI says no stayontop; it's turned on on the component, then only the dot size changes
			var first = ApplyComponent(new DmdBridgeSettings { NativeWindowStayOnTop = false }, new DmdBridgeSettings { NativeWindowStayOnTop = true },
				new DmdBridgeSettings { NativeWindowStayOnTop = false }, null, out var stayOnTop);
			Assert.That(first.NativeWindowStayOnTop, Is.True);
			Assert.That(stayOnTop, Is.True);

			var second = ApplyComponent(new DmdBridgeSettings { NativeWindowStayOnTop = true, DotSize = 0.9f }, new DmdBridgeSettings { NativeWindowStayOnTop = true, DotSize = 0.7f },
				new DmdBridgeSettings { NativeWindowStayOnTop = false, DotSize = 0.9f }, stayOnTop, out stayOnTop);
			Assert.That(second.NativeWindowStayOnTop, Is.True);
			Assert.That(second.DotSize, Is.EqualTo(0.7f));
			Assert.That(stayOnTop, Is.True);
		}

		private static void Set(DmdBridgePlayer dmd, string field, object value)
			=> typeof(DmdBridgePlayer).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dmd, value);

		// a check of the settings, as the bridge does them while it runs
		private static DmdBridgeSettings Load(DmdBridgePlayer dmd)
		{
			var settings = (DmdBridgeSettings)typeof(DmdBridgePlayer).GetMethod("LoadSettings", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dmd, null);
			Set(dmd, "_settings", settings);
			return settings;
		}

		[Test]
		public void AnIniEditedWithAnotherComponentChangeHasTheStacking()
		{
			// the INI says no stayontop, it's turned on on the component, then the INI is saved and the dot size changes
			// on the component before the same check: the INI holds, as when it's saved alone
			var ini = Path.Combine(Path.GetTempPath(), $"DmdDevice-{Guid.NewGuid():N}.ini");
			var envConfig = Environment.GetEnvironmentVariable("DMDDEVICE_CONFIG");
			var gameObject = new GameObject("DMD");
			try {
				// the user's DmdDevice.ini would go first
				Environment.SetEnvironmentVariable("DMDDEVICE_CONFIG", null);
				File.WriteAllText(ini, "[virtualdmd]\nstayontop = false\n");
				var saved = DateTime.UtcNow.AddMinutes(-10);
				File.SetLastWriteTimeUtc(ini, saved);
				var dmd = gameObject.AddComponent<DmdBridgePlayer>();
				Set(dmd, "_dmdDeviceIniPath", ini);
				Set(dmd, "_dotSize", 0.9f);
				Assert.That(Load(dmd).NativeWindowStayOnTop, Is.False, "the INI");

				Set(dmd, "_nativeWindowStayOnTop", true);
				Assert.That(Load(dmd).NativeWindowStayOnTop, Is.True, "turned on on the component");

				Set(dmd, "_dotSize", 0.7f);
				Assert.That(Load(dmd).NativeWindowStayOnTop, Is.True, "through another edit on the component");

				File.SetLastWriteTimeUtc(ini, saved.AddMinutes(1));
				Set(dmd, "_dotSize", 0.5f);
				var settings = Load(dmd);
				Assert.That(settings.NativeWindowStayOnTop, Is.False, "the INI saved since");
				Assert.That(settings.DotSize, Is.EqualTo(0.5f), "the component's dot size");

			} finally {
				Environment.SetEnvironmentVariable("DMDDEVICE_CONFIG", envConfig);
				Object.DestroyImmediate(gameObject);
				File.Delete(ini);
			}
		}

		[Test]
		public void ADmdElsewhereKeepsTheSetting()
		{
			Assert.That(OnTop(false, new RectInt(1920, 0, 512, 128), Player), Is.False, "on the next monitor, edge to edge");
			Assert.That(OnTop(true, new RectInt(1920, 0, 512, 128), Player), Is.True);
			// no player window to go by: in the editor, minimized, or in exclusive fullscreen
			Assert.That(OnTop(false, new RectInt(700, 40, 512, 128), null), Is.False);
			Assert.That(OnTop(true, new RectInt(700, 40, 512, 128), null), Is.True);
		}
	}
}
