#!/usr/bin/env python3
"""Echo server for the os.net network tests: echo-server.py PORT. Echoes UDP datagrams and TCP streams on
127.0.0.1:PORT (QEMU's user-mode network maps the guest's 10.0.2.2 to the host's loopback). Runs until killed."""
import socket
import sys
import threading

PORT = int(sys.argv[1])


def udp():
    server = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    server.bind(("127.0.0.1", PORT))
    while True:
        data, peer = server.recvfrom(65535)
        server.sendto(data, peer)


def tcp_client(connection):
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


threading.Thread(target=udp, daemon=True).start()
tcp()
