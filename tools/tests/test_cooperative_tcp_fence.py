import importlib.util
from pathlib import Path
import socket
import unittest

SPEC = importlib.util.spec_from_file_location('cooperative_fence',
    Path(__file__).resolve().parents[1] / 'check-cooperative-tcp-fence.py')
FENCE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(FENCE)


class CooperativeTcpFenceTests(unittest.TestCase):
    def test_stale_records_and_early_replacements_are_rejected(self):
        gate = FENCE.ReceiverFence()
        gate.offer(1, [10])
        receipt = gate.fence(1)
        gate.offer(1, [11])
        gate.offer(2, [20])
        with self.assertRaisesRegex(ValueError, 'acknowledgement'):
            gate.activate(2, object())
        with self.assertRaisesRegex(ValueError, 'next generation'):
            gate.activate(3, receipt)
        gate.activate(2, receipt)
        gate.offer(1, [12])
        gate.offer(2, [21])
        self.assertEqual(gate.executed, [(1, 10), (2, 21)])
        self.assertEqual(gate.discarded, 3)
        with self.assertRaisesRegex(ValueError, 'stale'):
            gate.fence(1)

    def test_fixed_size_prefix_does_not_consume_a_later_record(self):
        client, server = socket.socketpair()
        with client, server:
            client.sendall(b'old\nnew\n')
            self.assertEqual(FENCE.receive_prefix(server, 4), b'old\n')
            self.assertEqual(server.recv(4), b'new\n')
