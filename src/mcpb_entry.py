"""Entry point for the Claude Desktop extension (.mcpb, uv server type)."""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from inventor_mcp.server import main  # noqa: E402

main()
