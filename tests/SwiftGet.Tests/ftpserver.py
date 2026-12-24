"""FTP server for SwiftGet's tests (pyftpdlib).

    python ftpserver.py ROOT PORT [--tls CERTFILE] [--rate BYTES_PER_SEC]

Users: anonymous (read-only) and alice / secret. Prints "READY" when listening. Logs commands to stderr.
"""
import logging
import sys

from pyftpdlib.authorizers import DummyAuthorizer
from pyftpdlib.handlers import FTPHandler, ThrottledDTPHandler
from pyftpdlib.servers import FTPServer


def main():
    root, port = sys.argv[1], int(sys.argv[2])
    args = sys.argv[3:]
    tls = args[args.index("--tls") + 1] if "--tls" in args else None
    rate = int(args[args.index("--rate") + 1]) if "--rate" in args else 0

    auth = DummyAuthorizer()
    auth.add_anonymous(root)
    auth.add_user("alice", "secret", root, perm="elr")

    if tls:
        from pyftpdlib.handlers import TLS_FTPHandler
        handler = TLS_FTPHandler
        handler.certfile = tls
        handler.tls_control_required = True
        handler.tls_data_required = True
    else:
        handler = FTPHandler
    handler.authorizer = auth
    handler.passive_ports = None
    if rate:
        dtp = ThrottledDTPHandler
        dtp.read_limit = rate
        dtp.write_limit = rate
        handler.dtp_handler = dtp

    logging.basicConfig(level=logging.DEBUG, stream=sys.stderr, format="%(message)s")
    server = FTPServer(("127.0.0.1", port), handler)
    server.max_cons = 64
    server.max_cons_per_ip = 32
    print("READY", flush=True)
    server.serve_forever(handle_exit=True)


if __name__ == "__main__":
    main()
