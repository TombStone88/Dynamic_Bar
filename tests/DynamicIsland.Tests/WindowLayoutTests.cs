using System;
using System.Collections.Generic;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class WindowLayoutTests
    {
        private static readonly LayoutRect WorkArea = new(0, 0, 1920, 1040); // 1080p minus 40px taskbar

        [Fact]
        public void ResolveTargets_ThisAndTheseTwoAndLastOne_UseMruOrder()
        {
            var h1 = new IntPtr(101);
            var h2 = new IntPtr(102);
            var h3 = new IntPtr(103);

            var open = new List<WindowCandidate>
            {
                new(h3, "notepad", "Notes"),
                new(h1, "chrome", "Google Chrome"),
                new(h2, "Code", "Visual Studio Code")
            };
            var mru = new List<IntPtr> { h1, h2, h3 };

            var resThis = WindowLayoutService.ResolveTargets(new[] { "this" }, h1, open, mru);
            Assert.True(resThis.Success);
            Assert.Single(resThis.Windows);
            Assert.Equal(h1, resThis.Windows[0].Handle);

            var resTwo = WindowLayoutService.ResolveTargets(new[] { "these two" }, h1, open, mru);
            Assert.True(resTwo.Success);
            Assert.Equal(2, resTwo.Windows.Count);
            Assert.Equal(h1, resTwo.Windows[0].Handle);
            Assert.Equal(h2, resTwo.Windows[1].Handle);

            var resLast = WindowLayoutService.ResolveTargets(new[] { "the last one" }, h1, open, mru);
            Assert.True(resLast.Success);
            Assert.Single(resLast.Windows);
            Assert.Equal(h2, resLast.Windows[0].Handle);
        }

        [Fact]
        public void ResolveTargets_AmbiguousName_AsksWhichOne()
        {
            var open = new List<WindowCandidate>
            {
                new(new IntPtr(201), "chrome", "YouTube - Google Chrome"),
                new(new IntPtr(202), "chrome", "GitHub - Google Chrome")
            };

            var res = WindowLayoutService.ResolveTargets(new[] { "Chrome" }, new IntPtr(201), open, Array.Empty<IntPtr>());
            Assert.False(res.Success);
            Assert.Contains("More than one window matches", res.ErrorMessage);
        }

        [Fact]
        public void ResolveTargets_UnopenedApp_AsksBeforeOpening()
        {
            var open = new List<WindowCandidate>
            {
                new(new IntPtr(301), "notepad", "Untitled - Notepad")
            };

            var res = WindowLayoutService.ResolveTargets(new[] { "Spotify" }, new IntPtr(301), open, Array.Empty<IntPtr>());
            Assert.False(res.Success);
            Assert.Contains("not open", res.ErrorMessage);
        }

        [Fact]
        public void ComputeLayoutRects_LeftRightTopBottom_RespectTaskbarWorkArea()
        {
            var left = WindowLayoutService.ComputeLayoutRects(WorkArea, "left", 1)[0];
            Assert.Equal(new LayoutRect(0, 0, 960, 1040), left);

            var right = WindowLayoutService.ComputeLayoutRects(WorkArea, "right", 1)[0];
            Assert.Equal(new LayoutRect(960, 0, 960, 1040), right);

            var top = WindowLayoutService.ComputeLayoutRects(WorkArea, "top", 1)[0];
            Assert.Equal(new LayoutRect(0, 0, 1920, 520), top);

            var bottom = WindowLayoutService.ComputeLayoutRects(WorkArea, "bottom", 1)[0];
            Assert.Equal(new LayoutRect(0, 520, 1920, 520), bottom);
        }

        [Fact]
        public void ComputeLayoutRects_SideBySideThirdsAndQuarters_DivideWorkAreaEvenly()
        {
            var sideBySide = WindowLayoutService.ComputeLayoutRects(WorkArea, "side_by_side", 2);
            Assert.Equal(2, sideBySide.Count);
            Assert.Equal(960, sideBySide[0].Width);
            Assert.Equal(960, sideBySide[1].Left);
            Assert.Equal(960, sideBySide[1].Width);

            var thirds = WindowLayoutService.ComputeLayoutRects(WorkArea, "thirds", 3);
            Assert.Equal(3, thirds.Count);
            Assert.Equal(640, thirds[0].Width);
            Assert.Equal(640, thirds[1].Left);
            Assert.Equal(1280, thirds[2].Left);

            var quarters = WindowLayoutService.ComputeLayoutRects(WorkArea, "quarters", 4);
            Assert.Equal(4, quarters.Count);
            Assert.Equal(new LayoutRect(0, 0, 960, 520), quarters[0]);
            Assert.Equal(new LayoutRect(960, 0, 960, 520), quarters[1]);
            Assert.Equal(new LayoutRect(0, 520, 960, 520), quarters[2]);
            Assert.Equal(new LayoutRect(960, 520, 960, 520), quarters[3]);
        }

        [Fact]
        public void ResolveTargets_ThisSkipsMinimizedForMinimize_AndRestoresLastMinimized()
        {
            var hMinimized = new IntPtr(401);
            var hVisible = new IntPtr(402);

            var open = new List<WindowCandidate>
            {
                new(hMinimized, "notepad", "Notes"),
                new(hVisible, "chrome", "Google Chrome")
            };
            var mru = new List<IntPtr> { hMinimized, hVisible };

            // For minimize/maximize/layout: skip minimized window, pick hVisible
            var resActive = WindowLayoutService.ResolveTargets(
                new[] { "this" }, hMinimized, open, mru,
                isMinimizedCheck: h => h == hMinimized,
                excludeMinimizedForActive: true);
            Assert.True(resActive.Success);
            Assert.Equal(hVisible, resActive.Windows[0].Handle);

            // For restore: bring back the window just minimized (hMinimized)
            var resRestore = WindowLayoutService.ResolveTargets(
                new[] { "this" }, hVisible, open, mru,
                isMinimizedCheck: h => h == hMinimized,
                excludeMinimizedForActive: false,
                lastMinimizedHwnd: hMinimized);
            Assert.True(resRestore.Success);
            Assert.Equal(hMinimized, resRestore.Windows[0].Handle);
        }

        [Fact]
        public void WindowControlTool_IsRegisteredWithLayoutActions()
        {
            Assert.Contains("window_control", WindowsToolRegistry.AllowedIntelligenceTools);
            Assert.Contains(WindowsToolRegistry.GetSafeIntelligenceToolDefinitions(), t => t.Name == "window_control");
        }
    }
}
