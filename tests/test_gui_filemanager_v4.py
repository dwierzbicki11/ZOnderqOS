#!/usr/bin/env python3
"""Contract tests for ZonderqOS File Manager V4 complete UI overhaul."""
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]
FM = (ROOT / "source/GUI/Application/FileManagerApp.cs").read_text(encoding="utf-8")
BREADCRUMBS = (ROOT / "source/GUI/FileManagerBreadcrumbs.cs").read_text(encoding="utf-8")
LAYOUT = (ROOT / "source/GUI/FileManagerViewLayout.cs").read_text(encoding="utf-8")


class FileManagerV4Contracts(unittest.TestCase):
    def test_three_distinct_view_modes_exist(self):
        self.assertIn("Grid = 0", LAYOUT)
        self.assertIn("List = 1", LAYOUT)
        self.assertIn("Details = 2", LAYOUT)
        self.assertIn("RenderDetailsViewV4(", FM)
        self.assertIn("RenderListView(", FM)
        self.assertIn("SetViewMode(FileManagerViewMode.Grid)", FM)
        self.assertIn("SetViewMode(FileManagerViewMode.List)", FM)
        self.assertIn("SetViewMode(FileManagerViewMode.Details)", FM)

    def test_v4_layout_uses_shared_design_system_components(self):
        for symbol in (
            "UiComponents.DrawToolbarStrip",
            "UiComponents.DrawSearchField",
            "UiComponents.DrawStatusBadge",
            "UiComponents.DrawDashboardCard",
            "UiComponents.DrawTableFrame",
            "UiComponents.DrawTableRowSurface",
            "UiComponents.DrawEmptyState",
            "UiComponents.DrawProgressBar",
            "UiControls.DrawTabPill",
            "UiControls.DrawButton",
        ):
            self.assertIn(symbol, FM, f"Missing shared V4 component usage: {symbol}")

    def test_interactive_breadcrumbs_and_command_bar_wired(self):
        self.assertIn("RenderBreadcrumbsV4(", FM)
        self.assertIn("EnsureBreadcrumbs(", FM)
        self.assertIn("FileManagerBreadcrumbs.BuildSegments", FM)
        self.assertIn("RenderCommandBarV4(", FM)
        self.assertIn("HandleCommandBarClick(", FM)
        self.assertIn("RenderInspectorPaneV4(", FM)
        self.assertIn("HandleInspectorClick(", FM)

    def test_v4_dialogs_and_transfer_overlay_present(self):
        self.assertIn("RenderModernInputDialogV4(", FM)
        self.assertIn("RenderExtendedDialog(", FM)
        self.assertIn("RenderTransferOverlayV4(", FM)
        self.assertIn("Confirm Permanent Delete", FM)
        self.assertIn("Create New Folder", FM)
        self.assertIn("Rename Item", FM)

    def test_zero_linq_in_new_helpers(self):
        self.assertNotIn("System.Linq", BREADCRUMBS)
        self.assertNotIn("System.Linq", LAYOUT)


if __name__ == "__main__":
    unittest.main(verbosity=2)
