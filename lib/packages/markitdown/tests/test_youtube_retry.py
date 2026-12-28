"""Unit tests for YouTube transcript retry classification."""

import unittest

import requests

from markitdown.converters._youtube_converter import YouTubeConverter


class YouTubeRequestFailed(Exception):
    pass


def _http_error(status: int) -> requests.exceptions.HTTPError:
    response = requests.Response()
    response.status_code = status
    return requests.exceptions.HTTPError(f"{status} error", response=response)


def _wrapped_http_error(status: int) -> Exception:
    try:
        try:
            raise _http_error(status)
        except requests.exceptions.HTTPError:
            raise YouTubeRequestFailed("request failed")
    except YouTubeRequestFailed as exc:
        return exc


class YouTubeRetryTests(unittest.TestCase):
    def setUp(self) -> None:
        self.converter = YouTubeConverter()

    def _count_attempts(self, error: Exception) -> int:
        attempts = 0

        def fail() -> str:
            nonlocal attempts
            attempts += 1
            raise error

        with self.assertRaises(type(error)) as raised:
            self.converter._retry_operation(fail, retries=3, delay=0)

        self.assertIs(error, raised.exception)
        return attempts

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

    def test_retries_transient_network_and_http_errors(self) -> None:
        for error in (
            ConnectionError("reset"),
            requests.exceptions.ConnectionError("reset"),
            requests.exceptions.ReadTimeout("slow"),
            _http_error(429),
            _wrapped_http_error(503),
        ):
            with self.subTest(error=type(error).__name__):
                self.assertEqual(3, self._count_attempts(error))

    def test_does_not_retry_permanent_or_unknown_errors(self) -> None:
        for error in (
            ValueError("unknown"),
            requests.exceptions.InvalidURL("bad url"),
            requests.exceptions.SSLError("bad certificate"),
            _http_error(404),
            _wrapped_http_error(404),
            YouTubeRequestFailed("no status"),
        ):
            with self.subTest(error=type(error).__name__):
                self.assertEqual(1, self._count_attempts(error))


if __name__ == "__main__":
    unittest.main()
