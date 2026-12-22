"""E2E tests for Feature F4: Automation Bridge protocol, commands, policies, and cancellation."""

from __future__ import annotations

import json
from pathlib import Path
import stat
import time
import unittest

from tests.e2e.client._helpers import (
    SharedClientTestCase,
    assert_command_error,
    get_e2e_context,
    spawn_client,
)
from tests.e2e.harness.client_driver import (
    AutomationBridgeClient,
    AutomationProtocolError,
)
from tests.e2e.harness.reporting import feature, tier


class TestAutomationBridgeF4(SharedClientTestCase):
    """Tier 1 & protocol Tier 2 tests for F4 Automation Bridge & Commands."""

    LOGIN_ROLE = "engineer"

    @tier(1)
    @feature("F4")
    def test_discovery_file_permissions_and_schema(self) -> None:
        auto_dir = self.client_proc.data_dir / "automation"
        files = list(auto_dir.glob("bridge-*.json"))
        self.assertEqual(len(files), 1, f"Expected single discovery file, found {files}")
        disc_path = files[0]
        mode = stat.S_IMODE(disc_path.stat().st_mode)
        self.assertEqual(mode, 0o600, f"Discovery file must be 0600, got {oct(mode)}")

        data = json.loads(disc_path.read_text(encoding="utf-8"))
        self.assertEqual(data.get("protocol"), "hackpdm-automation")
        self.assertEqual(data.get("protocolVersion"), "1.0")
        self.assertEqual(data.get("framing"), "ndjson")
        self.assertIsInstance(data.get("pid"), int)
        self.assertTrue(Path(data["unixSocketPath"]).exists())
        self.assertGreaterEqual(len(data.get("token", "")), 16)
        policy = data.get("policy") or {}
        self.assertFalse(policy.get("readOnly"))
        self.assertTrue(policy.get("allowDestructive"))
        self.assertEqual(policy.get("denied"), [])

    @tier(1)
    @feature("F4")
    def test_handshake_ping_and_automation_describe(self) -> None:
        info = self.bridge.protocol_info or {}
        self.assertEqual(info.get("protocolVersion"), "1.0")
        self.assertEqual(info.get("product"), "HackPDM")
        self.assertGreaterEqual(info.get("commandCount", 0), 50)

        pong = self.bridge.ping()
        self.assertIs(pong.get("pong"), True)
        self.assertTrue(pong.get("time"))

        desc = self.bridge.call("automation.describe")
        self.assertEqual(desc.get("protocolVersion"), "1.0")
        self.assertIs(desc.get("uiAvailable"), True)
        self.assertIs(desc.get("loggedIn"), True)
        self.assertGreaterEqual(desc.get("commandCount", 0), 50)

    @tier(1)
    @feature("F4")
    def test_commands_list_filtering_and_odoo_models(self) -> None:
        pdm_cmds = self.bridge.list_commands(category="pdm")
        pdm_names = {c["name"] for c in pdm_cmds}
        self.assertTrue(
            {"pdm.get_latest", "pdm.checkout", "pdm.commit", "pdm.undo_checkout", "pdm.delete"}.issubset(pdm_names),
            f"Missing PDM commands in {pdm_names}",
        )

        graph_cmds = self.bridge.list_commands(search="graph")
        self.assertTrue(any(c["name"] == "graph.load" for c in graph_cmds))

        models = self.bridge.call("odoo.models")
        self.assertEqual(len(models), 17, f"Expected 17 documented odoo.models, got {len(models)}")
        by_name = {m["model"]: m["purpose"] for m in models}
        self.assertIn("hp.version", by_name)
        self.assertIn("hp_version_relationship", by_name["hp.version"])
        self.assertNotIn("hp.version.relationship", by_name)

    @tier(1)
    @feature("F4")
    def test_events_subscribe_and_poll_on_navigation(self) -> None:
        sub = self.bridge.subscribe("ui.")
        self.assertIs(sub.get("subscribed"), True)
        start_seq = int(sub.get("lastSequence", 0))
        try:
            self.bridge.call("nav.go", {"page": "Configuration"})
            ev = self.bridge.wait_event(
                lambda e: e.get("kind") == "ui.navigated"
                and (e.get("payload") or {}).get("page") == "ConfigurationView",
                timeout=10.0,
            )
            self.assertEqual(ev["payload"]["page"], "ConfigurationView")

            polled = self.bridge.call(
                "events.poll",
                {"after": start_seq, "kind_prefix": "ui."},
            )
            kinds = [e.get("kind") for e in polled.get("events", [])]
            self.assertIn("ui.navigated", kinds)
        finally:
            unsub = self.bridge.unsubscribe()
            self.assertIs(unsub.get("subscribed"), False)

    @tier(1)
    @feature("F4")
    def test_operations_status_and_file_manager_open_folder(self) -> None:
        opened = self.bridge.call(
            "file_manager.open_folder",
            {"path": "Projects/Assembly", "file_name": "arm.sldasm"},
            timeout=30.0,
        )
        self.assertIs(opened.get("loaded"), True)
        self.assertGreaterEqual(opened.get("entryCount", 0), 5)
        selected_names = [e.get("name") for e in opened.get("selectedEntries", [])]
        self.assertIn("arm.sldasm", selected_names)

        op_status = self.bridge.call("operations.status", {"lines": 10})
        self.assertIn("state", op_status)
        self.assertIn("log", op_status)
        self.assertIn("openDialogs", op_status)

    @tier(1)
    @feature("F4")
    def test_cancel_request_cancels_inflight_command(self) -> None:
        t0 = time.monotonic()
        req_id, fut = self.bridge.call_async(
            "events.wait",
            {"kind_prefix": "never.emitted.e2e.", "timeout_ms": 30000},
            timeout=35.0,
        )
        time.sleep(0.15)
        cancelled = self.bridge.cancel(req_id, timeout=5.0)
        self.assertIs(cancelled, True)

        res = fut.result(timeout=5.0)
        elapsed = time.monotonic() - t0
        self.assertLess(elapsed, 5.0, f"Cancelled command took too long: {elapsed:.2f}s")
        self.assertIs(res.get("ok"), False)
        self.assertEqual((res.get("error") or {}).get("code"), "cancelled")

    @tier(2)
    @feature("F4")
    def test_wrong_token_and_missing_initialize_rejected(self) -> None:
        disc = self.client_proc._discovery_info or {}
        sock_path = disc["unixSocketPath"]

        # 1. Sending ping before initialize -> -32002
        with AutomationBridgeClient(sock_path, self.bridge.token) as raw_cli:
            with self.assertRaises(AutomationProtocolError) as ctx_uninit:
                raw_cli.ping(timeout=5.0)
            self.assertEqual(ctx_uninit.exception.code, -32002)

        # 2. Wrong token on initialize -> -32001
        with AutomationBridgeClient(sock_path, "wrong-token-1234567890") as bad_cli:
            with self.assertRaises(AutomationProtocolError) as ctx_bad_tok:
                bad_cli.initialize(timeout=5.0)
            self.assertEqual(ctx_bad_tok.exception.code, -32001)

    @tier(2)
    @feature("F4")
    def test_malformed_json_and_duplicate_initialize_rejected(self) -> None:
        disc = self.client_proc._discovery_info or {}
        sock_path = disc["unixSocketPath"]

        with AutomationBridgeClient(sock_path, self.bridge.token) as cli:
            cli.initialize()

            parse_err = cli.send_raw_request("{invalid-json")
            self.assertIsNotNone(parse_err)
            self.assertEqual(parse_err["error"]["code"], -32700)

            non_obj = cli.send_raw_request("[1, 2, 3]")
            self.assertIsNotNone(non_obj)
            self.assertEqual(non_obj["error"]["code"], -32600)

            dup_init = cli.send_raw_request(
                {
                    "jsonrpc": "2.0",
                    "id": 99001,
                    "method": "initialize",
                    "params": {"token": self.bridge.token},
                }
            )
            self.assertIsNotNone(dup_init)
            self.assertEqual(dup_init["error"]["code"], -32600)

            assert_command_error(self, lambda: cli.call("no.such.command"), "unknown_command")

    @tier(2)
    @feature("F4")
    def test_as01_screenshot_save_path_containment(self) -> None:
        outside = Path("/tmp") / f"hackpdm_as01_escape_{self.client_proc.run_tag}.png"
        self.addCleanup(lambda: outside.unlink(missing_ok=True))
        traversal_target = self.client_proc.isolated_home.parent / f"hackpdm_as01_trav_{self.client_proc.run_tag}.png"
        self.addCleanup(lambda: traversal_target.unlink(missing_ok=True))
        traversal = str(self.client_proc.isolated_home / "screenshots" / ".." / ".." / traversal_target.name)
        wrong_ext = self.client_proc.isolated_home / "screenshots" / "not_a_png.txt"
        self.addCleanup(lambda: wrong_ext.unlink(missing_ok=True))

        for bad_path in (str(outside), traversal, "/", str(wrong_ext)):
            assert_command_error(
                self,
                lambda p=bad_path: self.bridge.call("ui.screenshot", {"save_path": p}),
                "invalid_arguments",
            )
        self.assertFalse(outside.exists())
        self.assertFalse(traversal_target.exists())
        self.assertFalse(wrong_ext.exists())

    @tier(2)
    @feature("F4")
    def test_as02_vm_redacts_odoo_password(self) -> None:
        eng_pw = self.ctx.vault.engineer.password
        self.bridge.call("nav.go", {"page": "Configuration"})
        self.bridge.call("ui.wait_for", {"name": "OdooAddress"}, timeout=10.0, raise_on_failure=False)
        deadline = time.monotonic() + 10.0
        while time.monotonic() < deadline:
            if any(v.get("key") == "OdooSettingsViewModel" for v in self.bridge.call("vm.list")):
                break
            time.sleep(0.15)
        else:
            self.fail("OdooSettingsViewModel did not become live on Configuration page")

        desc = self.bridge.call("vm.describe", {"vm": "OdooSettingsViewModel", "values": True})
        self.assertNotIn(eng_pw, json.dumps(desc))
        props = {p["name"]: p for p in desc.get("properties", [])}
        self.assertIn("OdooPass", props)
        self.assertIs(props["OdooPass"].get("sensitive"), True)
        self.assertEqual(props["OdooPass"].get("value"), "[redacted]")

        pw_val = self.bridge.call("vm.get", {"vm": "OdooSettingsViewModel", "property": "OdooPass"})
        self.assertEqual(pw_val, "[redacted]")
        self.assertNotIn(eng_pw, str(pw_val))

    @tier(2)
    @feature("F4")
    def test_as03_session_login_override_without_password_preserves_settings(self) -> None:
        before_cfg = self.bridge.call("config.get")["odoo"]
        settings_path = self.client_proc.config_dir / "settings.json"
        before_settings = json.loads(settings_path.read_text(encoding="utf-8")) if settings_path.is_file() else {}

        assert_command_error(
            self,
            lambda: self.bridge.call(
                "session.login",
                {"address": "evil.example.invalid", "port": "8443", "https": True},
            ),
            "invalid_arguments",
        )
        after_cfg = self.bridge.call("config.get")["odoo"]
        for key in ("OdooAddress", "OdooPort", "OdooUseHttps", "OdooDb", "OdooUrl"):
            self.assertEqual(after_cfg.get(key), before_cfg.get(key))
        after_settings = json.loads(settings_path.read_text(encoding="utf-8")) if settings_path.is_file() else {}
        for key in ("OdooAddress", "OdooPort", "OdooUseHttps", "OdooDb"):
            self.assertEqual(after_settings.get(key), before_settings.get(key))

    @tier(2)
    @feature("F4")
    def test_as04_vm_call_rejects_unallowlisted_method(self) -> None:
        self.bridge.call("nav.go", {"page": "ProfileManager"})
        deadline = time.monotonic() + 10.0
        while time.monotonic() < deadline:
            if any(v.get("key") == "ProfileManagerViewModel" for v in self.bridge.call("vm.list")):
                break
            time.sleep(0.15)
        else:
            self.fail("ProfileManagerViewModel did not become live")

        assert_command_error(
            self,
            lambda: self.bridge.call("vm.call", {"vm": "ProfileManagerViewModel", "method": "AbleToLoginAsync"}),
            "disabled",
        )

    @tier(2)
    @feature("F4")
    def test_as05_protected_settings_and_apply_profile_containment(self) -> None:
        for protected_key in (
            "AutomationBridgeEnabled",
            "AutomationReadOnly",
            "AutomationNoDestructive",
            "OdooAddress",
            "OdooPort",
            "OdooDb",
            "OdooUseHttps",
            "OdooCredentialTarget",
            "OdooCredentialScope",
            "PWAPathAbsolute",
            "TemporaryPath",
        ):
            assert_command_error(
                self,
                lambda k=protected_key: self.bridge.call("settings.set", {"key": k, "value": "tampered"}),
                "disabled",
            )

        outside_profile = Path("/tmp") / f"hackpdm_as05_outside_{self.client_proc.run_tag}.json"
        traversal_profile = str(self.client_proc.isolated_home / "profiles" / ".." / ".." / "outside.json")
        for bad_profile in (str(outside_profile), traversal_profile):
            assert_command_error(
                self,
                lambda p=bad_profile: self.bridge.call("session.apply_profile", {"path": p}),
                "invalid_arguments",
            )

    @tier(2)
    @feature("F4")
    def test_as06_oversized_utf8_frames_rejected(self) -> None:
        disc = self.client_proc._discovery_info or {}
        sock_path = disc["unixSocketPath"]

        def _send_oversized_and_read_error(cli: AutomationBridgeClient, raw_frame: bytes, timeout: float = 10.0) -> dict:
            with cli._null_cond:
                cli._null_responses.clear()
            try:
                cli._sock.sendall(raw_frame)
            except OSError:
                pass
            deadline = time.monotonic() + timeout
            with cli._null_cond:
                while not cli._null_responses:
                    remaining = deadline - time.monotonic()
                    if remaining <= 0 or not cli._reader_thread.is_alive():
                        break
                    cli._null_cond.wait(timeout=min(remaining, 0.25))
                if not cli._null_responses:
                    self.fail("Expected JSON-RPC -32600 error response for oversized frame")
                return cli._null_responses.popleft()

        # Pre-auth frame > 64 KiB (MaxPreAuthLineBytes)
        preauth_frame = (
            b'{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"token":"'
            + (b"x" * (65 * 1024))
            + b'"}}\n'
        )
        with AutomationBridgeClient(sock_path, self.bridge.token) as pre_cli:
            err_pre = _send_oversized_and_read_error(pre_cli, preauth_frame)
            self.assertEqual(err_pre["error"]["code"], -32600)
            self.assertIn("too large", err_pre["error"]["message"].lower())

        # Authenticated UTF-8 frame > 16 MiB (MaxLineBytes)
        oversized_frame = (
            b'{"jsonrpc":"2.0","id":1,"method":"ping","pad":"'
            + (b"a" * (16 * 1024 * 1024))
            + b'"}\n'
        )
        with AutomationBridgeClient(sock_path, self.bridge.token) as big_cli:
            big_cli.initialize()
            err_big = _send_oversized_and_read_error(big_cli, oversized_frame)
            self.assertEqual(err_big["error"]["code"], -32600)
            self.assertIn("too large", err_big["error"]["message"].lower())

        self.assertIs(self.bridge.ping().get("pong"), True)


class TestAutomationPoliciesAndShutdownF4(unittest.TestCase):
    """Tier 2 policy isolation and non-blocking shutdown tests for F4."""

    @classmethod
    def setUpClass(cls) -> None:
        super().setUpClass()
        cls.ctx = get_e2e_context()

    @tier(2)
    @feature("F4")
    def test_readonly_policy_blocks_state_changes(self) -> None:
        with spawn_client(self.ctx, read_only=True) as (proc, bridge):
            self.assertIs(bridge.ping().get("pong"), True)
            desc = bridge.call("automation.describe")
            self.assertIs(desc["policy"]["ReadOnly"], True)
            cfg = bridge.call("config.get")
            self.assertIn("vault", cfg)

            # AS-01: base64-only screenshot allowed, save_path refused without creating dirs/files
            shot = bridge.call("ui.screenshot", {"include_data": True})
            self.assertEqual(shot.get("mimeType"), "image/png")
            ro_shot_path = proc.isolated_home / "ro_shots" / "blocked.png"
            assert_command_error(
                self,
                lambda: bridge.call("ui.screenshot", {"save_path": str(ro_shot_path)}),
                "disabled",
            )
            self.assertFalse(ro_shot_path.exists())
            self.assertFalse(ro_shot_path.parent.exists())

            assert_command_error(
                self,
                lambda: bridge.call("settings.set", {"key": "e2e_ro_test", "value": "x"}),
                "disabled",
            )
            assert_command_error(
                self,
                lambda: bridge.call("nav.go", {"page": "Settings"}),
                "disabled",
            )
            assert_command_error(
                self,
                lambda: bridge.call(
                    "odoo.write",
                    {"model": "hp.entry", "ids": [1], "values": {"name": "x"}},
                ),
                "disabled",
            )

    @tier(2)
    @feature("F4")
    def test_no_destructive_policy_blocks_odoo_write_create_unlink_and_pdm_delete(self) -> None:
        with spawn_client(
            self.ctx,
            no_destructive=True,
            auto_login_user=self.ctx.vault.engineer,
        ) as (proc, bridge):
            desc = bridge.call("automation.describe")
            self.assertIs(desc["policy"]["AllowDestructive"], False)

            # Allowed read commands
            st = bridge.call("session.status")
            self.assertIs(st.get("loggedIn"), True)
            before_cfg = bridge.call("config.get")["odoo"]
            rows = bridge.call(
                "odoo.search_read",
                {"model": "hp.directory", "domain": [["id", "=", 1]], "fields": ["id", "name"]},
            )
            self.assertEqual(len(rows), 1)

            # Destructive commands & AS-01/03/04 dispatchers blocked with 'disabled'
            clean_eid = self.ctx.vault.sample_entries["clean"]
            clean_vid = self.ctx.vault.sample_versions["clean"]
            nd_shot = proc.isolated_home / "nd_shots" / "blocked.png"
            for cmd, args in (
                ("odoo.create", {"model": "hp.entry", "values": {"name": "x"}}),
                ("odoo.write", {"model": "hp.entry", "ids": [clean_eid], "values": {"name": "x"}}),
                ("odoo.unlink", {"model": "hp.entry", "ids": [clean_eid]}),
                ("odoo.execute", {"model": "hp.entry", "method": "search", "args": [[]]}),
                ("odoo.call", {"service": "common", "method": "version", "args": []}),
                ("entries.upload_preview", {"version_id": clean_vid, "base64": "AA=="}),
                ("pdm.delete", {"entry_ids": [clean_eid]}),
                ("pdm.permanent_delete", {"entry_ids": [clean_eid]}),
                ("pdm.download_versions", {"version_ids": [clean_vid]}),
                ("pdm.commit", {"paths": [str(proc.vault_dir / "dummy.sldprt")]}),
                ("pdm.undo_checkout", {"entry_ids": [clean_eid]}),
                ("pdm.clear_resumable_download", {}),
                ("file_manager.action", {"action": "GetLatestSelected"}),
                ("vm.invoke", {"vm": "ProfileManagerViewModel", "command": "CheckStatus"}),
                ("vm.call", {"vm": "AboutUpdatesViewModel", "method": "RefreshServerPolicy"}),
                ("vm.set", {"vm": "SearchOdooViewModel", "property": "MaxResults", "value": "10"}),
                ("ui.act", {"name": "AboutSection", "action": "invoke"}),
                ("dialogs.respond", {"result": "OK"}),
                ("files.open", {"path": str(proc.vault_dir / "dummy.txt")}),
                ("files.open_folder", {"path": str(proc.vault_dir)}),
                ("settings.set", {"key": "e2e_nd_test", "value": "x"}),
                ("session.apply_profile", {"path": str(proc.isolated_home / "p.json")}),
                ("ui.screenshot", {"save_path": str(nd_shot)}),
                ("session.login", {"address": "evil.example.invalid"}),
                ("session.login", {"database": "other_db"}),
                ("session.login", {"vault_path": str(proc.isolated_home / "alt_vault")}),
            ):
                assert_command_error(self, lambda c=cmd, a=args: bridge.call(c, a), "disabled")

            self.assertFalse(nd_shot.exists())
            self.assertEqual(bridge.call("config.get")["odoo"].get("OdooAddress"), before_cfg.get("OdooAddress"))
            self.assertEqual(bridge.call("config.get")["odoo"].get("OdooDb"), before_cfg.get("OdooDb"))

    @tier(2)
    @feature("F4")
    def test_as04_deny_pattern_blocks_file_manager_and_vm_invoke(self) -> None:
        with spawn_client(
            self.ctx,
            deny="pdm.permanent_delete,pdm.delete",
            auto_login_user=self.ctx.vault.engineer,
        ) as (_, bridge):
            bridge.call("nav.go", {"page": "HackFileManager"})
            deadline = time.monotonic() + 10.0
            while time.monotonic() < deadline:
                if any(v.get("key") == "HackFileManagerViewModel" for v in bridge.call("vm.list")):
                    break
                time.sleep(0.15)
            else:
                self.fail("HackFileManagerViewModel did not become live")

            for action in ("PermanentDeleteSelected", "LogicalDeleteSelected", "LocalDeleteSelected"):
                assert_command_error(
                    self,
                    lambda act=action: bridge.call("file_manager.action", {"action": act}),
                    "disabled",
                )
                assert_command_error(
                    self,
                    lambda act=action: bridge.call(
                        "vm.invoke",
                        {"vm": "HackFileManagerViewModel", "command": act},
                    ),
                    "disabled",
                )

    @tier(2)
    @feature("F4")
    def test_deny_pattern_blocks_category_wildcard(self) -> None:
        with spawn_client(self.ctx, deny="odoo.*,settings.set") as (_, bridge):
            st = bridge.call("session.status")
            self.assertIn("loggedIn", st)

            assert_command_error(self, lambda: bridge.call("odoo.version"), "disabled")
            assert_command_error(
                self,
                lambda: bridge.call("odoo.search_read", {"model": "hp.directory"}),
                "disabled",
            )
            assert_command_error(
                self,
                lambda: bridge.call("settings.set", {"key": "e2e_deny_key", "value": 1}),
                "disabled",
            )

    @tier(2)
    @feature("F4")
    def test_non_blocking_shutdown_under_active_subscription(self) -> None:
        with spawn_client(self.ctx) as (proc, bridge):
            bridge.subscribe("")
            bridge.call("nav.go", {"page": "Settings"})
            metrics = proc.stop(timeout=10.0, prefer_wm_close=True)
            self.assertFalse(metrics.timed_out, f"Shutdown timed out: {metrics}")
            self.assertTrue(metrics.clean_exit, f"Unclean exit: {metrics}")
            self.assertLess(metrics.elapsed_ms, 10000.0)
            self.assertTrue(metrics.discovery_cleaned, f"Discovery file not cleaned: {metrics}")
