#!/usr/bin/env python3
"""Static regression contracts for the Beta system and web browser.

These checks intentionally avoid booting Cosmos or contacting the network.  They
protect the lifecycle and memory-safety invariants that host-only WebEngineSmoke
tests cannot observe in the GUI application.
"""

from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[1]


def source(relative_path: str) -> str:
    return (ROOT / relative_path).read_text(encoding="utf-8")


PROJECT = source("ZonderqOS.csproj")
KERNEL = source("Kernel.cs")
BROWSER = source("source/GUI/Application/WebBrowserApp.cs")
HISTORY = source("source/Web/WebHistory.cs")
PAGE = source("source/Web/WebPage.cs")
WEB_SMOKE_PROJECT = source("tests/WebEngineSmoke/WebEngineSmoke.csproj")
WEB_SMOKE_PROGRAM = source("tests/WebEngineSmoke/Program.cs")


def method_body(text: str, signature: str, next_signature: str) -> str:
    """Return a method region bounded by the following known declaration."""
    start = text.index(signature)
    end = text.index(next_signature, start)
    return text[start:end]


class BetaSystemContracts(unittest.TestCase):
    def test_project_remains_on_stock_cosmos_gen3(self):
        self.assertIn('<Project Sdk="Cosmos.Sdk/3.0.100"', PROJECT)
        self.assertIn('<PackageReference Include="Cosmos.Kernel" Version="3.0.100"', PROJECT)
        self.assertIn('<PackageReference Include="Cosmos.Kernel.System" Version="3.0.100"', PROJECT)
        self.assertIn("NO private SMP/SMT runtime overlays", PROJECT)

    def test_required_desktop_subsystems_stay_enabled(self):
        for setting in (
            "CosmosEnableNetwork",
            "CosmosEnableStorage",
            "CosmosEnableMouse",
            "CosmosEnableKeyboard",
            "CosmosEnableGraphics",
            "CosmosEnableScheduler",
        ):
            self.assertRegex(PROJECT, rf"<{setting}(?:\s[^>]*)?>true</{setting}>")

    def test_kernel_still_enters_the_gui_manager(self):
        self.assertIn("GuiManager manager = new GuiManager();", KERNEL)
        self.assertIn("manager.Run();", KERNEL)


class BetaBrowserLifecycleContracts(unittest.TestCase):
    def test_close_cancels_workers_before_releasing_page_graph(self):
        body = method_body(BROWSER, "public override void Close()", "private static void SerialLine")
        required_in_order = (
            "CancelLoad();",
            "history.Clear();",
            "page = null;",
            "layout = null;",
            "loadedPage = null;",
            "base.Close();",
        )
        positions = [body.index(statement) for statement in required_in_order]
        self.assertEqual(sorted(positions), positions)

    def test_cancel_invalidates_inflight_navigation_and_images(self):
        body = method_body(BROWSER, "private void CancelLoad()", "private void StopImages()")
        self.assertIn("loadSequence++;", body)
        self.assertIn("loadCancel?.Cancel();", body)
        self.assertIn("loadCancel = null;", body)
        self.assertIn("StopImages();", body)

        image_body = method_body(BROWSER, "private void StopImages()", "private void StartImages()")
        self.assertIn("imageCancel?.Cancel();", image_body)
        self.assertIn("imageCancel = null;", image_body)
        self.assertIn("imagesPage = null;", image_body)
        self.assertIn("imagesRunning = false;", image_body)

    def test_stale_background_result_cannot_replace_current_page(self):
        update = method_body(BROWSER, "public override void Update()", "private void FinishLoad")
        self.assertIn("loadedPage = null;", update)
        self.assertRegex(
            update,
            r"if\s*\(loadedSequence\s*!=\s*loadSequence\)\s*return;",
        )

    def test_loading_redraw_is_throttled_for_single_core_stability(self):
        self.assertIn("private const long LoadingFrameMs = 250;", BROWSER)
        redraw = method_body(BROWSER, "public override bool NeedsContinuousRedraw", "public override void Close()")
        self.assertGreaterEqual(redraw.count("LoadingFrameMs"), 2)

    def test_browser_ui_messages_remain_english(self):
        expected = (
            "Could not load the page",
            "This page came from a form: Enter sends it again, Esc cancels",
            "Form not sent again",
            "Images stopped",
            "Reader view (F7: page style)",
            "Page style (F7: reader view)",
        )
        for message in expected:
            self.assertIn('"' + message + '"', BROWSER)


class BetaBrowserMemoryContracts(unittest.TestCase):
    def test_history_has_entry_and_ram_budgets(self):
        self.assertRegex(HISTORY, r"public const int MaxEntries\s*=\s*100;")
        self.assertRegex(
            HISTORY,
            r"public const long DefaultCacheBudgetBytes\s*=\s*24L\s*\*\s*1024\s*\*\s*1024;",
        )
        push = method_body(HISTORY, "public WebHistoryEntry Push", "public WebHistoryEntry Peek")
        self.assertIn("if (_entries.Count > MaxEntries)", push)
        self.assertIn("Trim();", push)

    def test_history_clear_releases_all_cached_page_references(self):
        clear = method_body(HISTORY, "public void Clear()", "public void SaveScroll")
        self.assertIn("_entries.Clear();", clear)
        self.assertIn("_index = -1;", clear)

    def test_history_trim_drops_shared_pages_atomically(self):
        trim = method_body(HISTORY, "public void Trim()", "private void DropPage")
        self.assertIn("used + size > CacheBudgetBytes", trim)
        self.assertIn("DropPage(e.Page);", trim)
        drop = HISTORY[HISTORY.index("private void DropPage"):]
        self.assertIn("if (ReferenceEquals(e.Page, page))", drop)
        self.assertIn("e.Page = null;", drop)

    def test_page_layout_can_be_explicitly_released_and_is_accounted(self):
        self.assertIn("(_layout?.EstimatedBytes ?? 0)", PAGE)
        release = method_body(PAGE, "public void ReleaseLayout()", "public WebLayout GetLayout")
        self.assertIn("_layout = null;", release)
        self.assertIn("_layoutWidth = -1;", release)

    def test_browser_collects_after_network_load_and_close(self):
        self.assertIn('CollectGarbage("load");', BROWSER)
        self.assertIn('CollectGarbage("close");', BROWSER)
        collect = method_body(BROWSER, "private static void CollectGarbage", "private void CancelLoad")
        self.assertIn("GC.Collect();", collect)
        self.assertIn("CosmosGc.GetHeapSizeBytes()", collect)
        self.assertIn("CosmosGc.GetFragmentedBytes()", collect)
        self.assertIn("catch", collect)


class BrowserSmokeCoverageContracts(unittest.TestCase):
    def test_host_smoke_suite_links_core_browser_components(self):
        linked = (
            "HtmlDocument.cs",
            "WebUrl.cs",
            "WebLayout.cs",
            "WebPage.cs",
            "WebForms.cs",
            "WebHistory.cs",
            "WebCookieJar.cs",
            "WebFlexGridLayout.cs",
            "WebImageDecoders.cs",
        )
        for filename in linked:
            self.assertIn(filename, WEB_SMOKE_PROJECT)

    def test_host_smoke_entrypoint_exercises_major_browser_features(self):
        calls = (
            "Parsing();",
            "Entities();",
            "Encodings();",
            "Urls();",
            "Layout();",
            "ReaderLayout();",
            "Forms();",
            "History();",
            "Css();",
            "Images();",
            "Robustness();",
            "CookieTests.Run(Check);",
        )
        for call in calls:
            self.assertIn(call, WEB_SMOKE_PROGRAM)


if __name__ == "__main__":
    unittest.main()
