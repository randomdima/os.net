#!/usr/bin/env python3
"""Echo server for the os.net network tests: echo-server.py PORT. Echoes UDP datagrams and TCP streams on
127.0.0.1:PORT (QEMU's user-mode network maps the guest's 10.0.2.2 to the host's loopback), and answers DNS
queries on UDP PORT+1 from a fixed zone, and HTTP on TCP PORT+2 (GET: a greeting naming the path; POST: the body
back, reversed). Runs until killed."""
import http.server
import socket
import struct
import sys
import threading

PORT = int(sys.argv[1])

# name -> (canonical name or None, IPv4 addresses)
ZONE = {
    "echo.osnet.test": (None, ["10.0.2.2"]),
    "multi.osnet.test": (None, ["192.0.2.1", "192.0.2.2"]),
    "alias.osnet.test": ("echo.osnet.test", ["10.0.2.2"]),
}


def udp():
    server = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    server.bind(("127.0.0.1", PORT))
    while True:
        data, peer = server.recvfrom(65535)
        server.sendto(data, peer)


def tcp_client(connection):
    # Without Nagle: its wait for the ACK of the last chunk (up to Linux's 40 ms delayed ACK, between QEMU's slirp and
    # this socket) would be timed as the guest's.
    connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    with connection:
        while True:
            data = connection.recv(65536)
            if not data:
                return
            connection.sendall(data)


def tcp():
    server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    server.bind(("127.0.0.1", PORT))
    server.listen()
    while True:
        connection, _ = server.accept()
        threading.Thread(target=tcp_client, args=(connection,), daemon=True).start()


def encode_name(name):
    return b"".join(bytes([len(label)]) + label.encode() for label in name.split(".")) + b"\0"


def dns_answer(query):
    """A reply to one standard A query: answers from ZONE (a CNAME first for aliases), else NXDOMAIN."""
    ident, _flags, questions = struct.unpack(">HHH", query[:6])
    offset, labels = 12, []
    while query[offset]:
        labels.append(query[offset + 1:offset + 1 + query[offset]].decode())
        offset += 1 + query[offset]
    question = query[12:offset + 5]
    qtype, qclass = struct.unpack(">HH", query[offset + 1:offset + 5])
    name = ".".join(labels).lower()
    canonical, addresses = ZONE.get(name, (None, [])) if (qtype, qclass) == (1, 1) else (None, [])
    records = b""
    count = 0
    owner = b"\xc0\x0c"                                  # pointer to the question's name
    if canonical:
        target = encode_name(canonical)
        records += owner + struct.pack(">HHIH", 5, 1, 300, len(target)) + target
        owner = encode_name(canonical)
        count += 1
    for address in addresses:
        records += owner + struct.pack(">HHIH", 1, 1, 300, 4) + socket.inet_aton(address)
        count += 1
    rcode = 0 if addresses else 3
    header = struct.pack(">HHHHHH", ident, 0x8180 | rcode, 1, count, 0, 0)
    return header + question + records


def dns():
    server = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    server.bind(("127.0.0.1", PORT + 1))
    while True:
        query, peer = server.recvfrom(512)
        try:
            server.sendto(dns_answer(query), peer)
        except (IndexError, struct.error, UnicodeDecodeError):
            pass


class HttpHandler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def reply(self, body, content_type="text/plain; charset=utf-8"):
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        self.reply(f"hello from the host: {self.path}".encode())

    def do_POST(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", "0")))
        self.reply(body[::-1], "application/octet-stream")

    def log_message(self, format, *args):
        pass


def http_serve():
    http.server.ThreadingHTTPServer(("127.0.0.1", PORT + 2), HttpHandler).serve_forever()


threading.Thread(target=udp, daemon=True).start()
threading.Thread(target=http_serve, daemon=True).start()
threading.Thread(target=dns, daemon=True).start()
tcp()
