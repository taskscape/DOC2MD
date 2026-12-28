"""Unit tests for YouTube transcript retry classification."""

import unittest

from markitdown.converters._youtube_converter import YouTubeConverter


class _PermanentTranscriptError(Exception):
    pass


_PermanentTranscriptError.__name__ = "TranscriptsDisabled"


class YouTubeRetryTests(unittest.TestCase):
    def setUp(self) -> None:
        self.converter = YouTubeConverter()

    def test_retries_transient_errors_then_returns_result(self) -> None:
        attempts = {"count": 0}

        def flaky() -> str:
            attempts["count"] += 1
            if attempts["count"] < 3:
                raise TimeoutError("temporary")
            return "ok"

        result = self.converter._retry_operation(flaky, retries=3, delay=0)

        self.assertEqual("ok", result)
        self.assertEqual(3, attempts["count"])

    def test_does_not_retry_permanent_transcript_errors(self) -> None:
        attempts = {"count": 0}

        def missing() -> str:
            attempts["count"] += 1
            raise _PermanentTranscriptError("no captions")

        with self.assertRaises(_PermanentTranscriptError):
            self.converter._retry_operation(missing, retries=3, delay=0)

        self.assertEqual(1, attempts["count"])

    def test_reraises_the_last_transient_error(self) -> None:
        def always_fails() -> str:
            raise ConnectionError("reset")

        with self.assertRaises(ConnectionError) as raised:
            self.converter._retry_operation(always_fails, retries=3, delay=0)

        self.assertEqual("reset", str(raised.exception))


if __name__ == "__main__":
    unittest.main()
