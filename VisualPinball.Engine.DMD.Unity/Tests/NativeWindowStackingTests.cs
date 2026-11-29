// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
// SPDX-License-Identifier: MIT
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using VisualPinball.Engine.DMD.Unity;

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
