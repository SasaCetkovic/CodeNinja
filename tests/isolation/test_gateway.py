"""Run the worker HTTP handler over in-memory pipes; no Docker or network required."""
import io
import struct
import unittest
from unittest.mock import Mock, patch

import gateway


def frame(*parts):
    return b''.join(struct.pack('!I', part) if isinstance(part, int) else part for part in parts)


def worker():
    connection = Mock()
    connection.makefile.return_value = io.BytesIO(b'POST /v1/chat/completions HTTP/1.0\r\nContent-Length: 2\r\n\r\n{}')
    return connection


class GatewayTests(unittest.TestCase):
    def test_only_an_opted_in_launcher_receives_the_system_prompt_handshake(self):
        with patch.dict(gateway.os.environ, {}, clear=True):
            self.assertEqual(gateway.ready_frame(), b'CN02')
            gateway.os.environ['CODENINJA_GATEWAY_READY'] = 'CN03'
            self.assertEqual(gateway.ready_frame(), b'CN03')

    def test_disconnect_at_headers_or_in_stream_drains_only_current_response(self):
        for failure in ([BrokenPipeError()], [None, ConnectionResetError()]):
            with self.subTest(failure=failure), patch.object(gateway, 'sys') as pipes:
                pipes.stdin.buffer = io.BytesIO(frame(200, 3, b'old', 4, b'tail', 0, 200, 3, b'new', 0))
                pipes.stdout.buffer = io.BytesIO()
                first, second = worker(), worker()
                first.sendall.side_effect = failure
                gateway.Handler(first, (), None)
                gateway.Handler(second, (), None)
                self.assertEqual(second.sendall.call_count, 2)
                second.sendall.assert_called_with(b'new')
                self.assertEqual(pipes.stdout.buffer.getvalue(), frame(2, b'{}', 2, b'{}'))
                self.assertFalse(pipes.stdin.buffer.read())

    def test_idle_client_is_timed_out_before_submitting_a_request(self):
        with patch.object(gateway, 'sys') as pipes:
            connection = worker()
            connection.makefile.return_value = Mock()
            connection.makefile.return_value.readline.side_effect = TimeoutError
            gateway.Handler(connection, (), None)
            connection.settimeout.assert_called_once_with(10)
            pipes.stdout.buffer.write.assert_not_called()

    def test_short_host_frame_is_fatal_even_after_disconnect(self):
        with patch.object(gateway, 'sys') as pipes:
            pipes.stdin.buffer = io.BytesIO(frame(200, 10, b'part'))
            connection = worker()
            connection.sendall.side_effect = BrokenPipeError
            with self.assertRaises(SystemExit):
                gateway.Handler(connection, (), None)
            self.assertFalse(pipes.stdin.buffer.read())
