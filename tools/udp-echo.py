#!/usr/bin/env python3
"""UDP echo server for the os.net network tests: udp-echo.py PORT. Echoes every datagram on 127.0.0.1:PORT
(QEMU's user-mode network maps the guest's 10.0.2.2 to the host's loopback). Runs until killed."""
import socket
import sys

server = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
server.bind(("127.0.0.1", int(sys.argv[1])))
while True:
    data, peer = server.recvfrom(65535)
    server.sendto(data, peer)
