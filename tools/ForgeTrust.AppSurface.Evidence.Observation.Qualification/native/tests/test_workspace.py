"""Portable checks for the shared source and helper image validation."""

from pathlib import Path
import stat
from types import SimpleNamespace
import unittest
import unittest.mock as mock

from procedures import workspace


class WorkspaceHardeningTests(unittest.TestCase):
    def test_sealed_tree_rejects_unlisted_policy_file(self):
        directory = SimpleNamespace(st_mode=stat.S_IFDIR | 0o555, st_uid=0, st_gid=0)
        leaf = SimpleNamespace(st_mode=stat.S_IFREG | 0o444, st_uid=0, st_gid=0, st_nlink=1)
        with (mock.patch.object(workspace, "check_deadline"),
              mock.patch.object(workspace.os, "walk", return_value=[("/unused", [], ["fixture-policy.json"])]),
              mock.patch.object(Path, "lstat", side_effect=[directory, leaf])):
            with self.assertRaisesRegex(workspace.Reject, "sealed-extra-file"):
                workspace.verify_materialized(Path("/unused"), {"files": {}, "directories": {"."}}, 1)

    def test_sealed_walk_aborts_on_traversal_error(self):
        def broken_walk(_root, *, topdown, followlinks, onerror):
            self.assertTrue(topdown)
            self.assertFalse(followlinks)
            onerror(PermissionError("cannot inspect child"))
            return iter(())

        with mock.patch.object(workspace, "check_deadline"), \
             mock.patch.object(workspace.os, "walk", side_effect=broken_walk):
            with self.assertRaisesRegex(workspace.Reject, "sealed-tree-traversal"):
                workspace.verify_materialized(Path("/unused"), {"files": {}, "directories": {"."}}, 1)
