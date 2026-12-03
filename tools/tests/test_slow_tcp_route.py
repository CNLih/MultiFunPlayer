import importlib.util
from pathlib import Path
import socket
import unittest


SPEC = importlib.util.spec_from_file_location(
    "slow_tcp_route", Path(__file__).resolve().parents[1] / "check-slow-tcp-route.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class SlowTcpRouteTests(unittest.TestCase):
    def test_queue_inspection_does_not_consume_bytes(self):
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            listener.listen()
            with socket.create_connection(listener.getsockname(), timeout=1) as sender:
                with listener.accept()[0] as receiver:
                    payload = b"L01000I10\n"
                    sender.sendall(payload)
                    self.assertEqual([receiver], MODULE.select.select([receiver], [], [], 1)[0])
                    self.assertEqual(len(payload), MODULE.queued_bytes(receiver))
                    self.assertEqual(payload, receiver.recv(1024))
                    self.assertEqual(0, MODULE.queued_bytes(receiver))

    def test_prefix_excludes_lines_crossing_either_boundary(self):
        prefix = b"000I10\nL01010I10\nL010"
        self.assertEqual(1, MODULE.runs_old_prefix(prefix, True))
        self.assertEqual(2, MODULE.runs_old_prefix(prefix, False))
        self.assertEqual(0, MODULE.runs_old_prefix(b"L010", True))

    def test_independent_counterexample_needs_exact_old_plateau_and_healthy_control(self):
        spec = importlib.util.spec_from_file_location(
            'stock_tcp_audit', Path(__file__).resolve().parents[1] / 'audit-stock-tcp-stall.py')
        audit = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(audit)
        prefix = b'998I10\nL02000I10\nL020'
        case = dict(result='fail', gracefulShutdown=True,
                    failures=['pre-seek TCP lines replayed after the peer resumed reading'],
                    oldPrefixStartsPartial=True, bytesAlreadyQueuedOnSlowPeerBeforeSeek=len(prefix),
                    bytesQueuedOnSlowPeerAtResume=len(prefix) + 10, oldCompleteLinesDeliveredAfterResume=1,
                    slowFinalL0=7999, healthyFinalL0=8999, requestedReadStallSeconds=1,
                    actualReadStallSeconds=1.01, healthyFramesDuringStall=100)
        self.assertEqual(1, audit.audit_case(case, prefix)['oldCompleteLines'])
        with self.assertRaisesRegex(ValueError, 'not the original L0 plateau'):
            audit.audit_case(case, prefix.replace(b'L02000', b'L07999'))
        with self.assertRaisesRegex(ValueError, 'healthy control'):
            audit.audit_case({**case, 'healthyFramesDuringStall': 0}, prefix)

    def test_navigation_can_count_valid_r0_only_without_hiding_invalid_lines(self):
        sender, receiver = socket.socketpair()
        with sender, receiver:
            wire = MODULE.Wire(receiver, allow_non_l0_line=MODULE.re.compile(rb'R0[0-9]{4}(?:I[0-9]+)?'))
            sender.sendall(b'R04999I10\nL02000I10\n')
            wire.read()
            self.assertEqual(1, wire.other_axis_lines)
            self.assertEqual([2000], [value for _, value in wire.records])
            sender.sendall(b'R0BAD\n')
            with self.assertRaisesRegex(ValueError, 'missing or ambiguous L0'):
                wire.read()
