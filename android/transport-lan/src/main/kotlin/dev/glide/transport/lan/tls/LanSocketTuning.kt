package dev.glide.transport.lan.tls

import java.net.ServerSocket
import java.net.Socket

/**
 * High-throughput TCP socket options matching Desktop TLS transport (2 MiB windows + TCP_NODELAY).
 *
 * Calls are individually guarded with [runCatching] because kernels may cap rmem/wmem or
 * reject socket tuning on closed/mock descriptors.
 */
internal object LanSocketTuning {
    const val HIGH_THROUGHPUT_SOCKET_BUFFER_BYTES = 2 * 1024 * 1024 // 2 MiB

    fun applyPreBindServerOptions(serverSocket: ServerSocket) {
        runCatching { serverSocket.receiveBufferSize = HIGH_THROUGHPUT_SOCKET_BUFFER_BYTES }
    }

    fun applyHighThroughputOptions(socket: Socket) {
        runCatching { socket.tcpNoDelay = true }
        runCatching { socket.keepAlive = true }
        runCatching { socket.sendBufferSize = HIGH_THROUGHPUT_SOCKET_BUFFER_BYTES }
        runCatching { socket.receiveBufferSize = HIGH_THROUGHPUT_SOCKET_BUFFER_BYTES }
    }
}
