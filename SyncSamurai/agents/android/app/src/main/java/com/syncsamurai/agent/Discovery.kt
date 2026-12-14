package com.syncsamurai.agent

import android.content.Context
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.SocketTimeoutException

/** Finds SyncSamurai PCs on the Wi-Fi network (see SyncSamurai.Receiver/Discovery.cs on the PC). */
object Discovery {
    private const val QUERY = "SYNCSAMURAI-FIND 1"

    data class Pc(val name: String, val address: String, val fingerprint: String)

    /** Asks the whole network and collects answers. [wanted]: stop as soon as the PC with this certificate answers. */
    fun find(port: Int = Api.DEFAULT_PORT, wanted: String? = null, timeoutMs: Long = 3000): List<Pc> {
        val found = linkedMapOf<String, Pc>()
        try {
            DatagramSocket().use { socket ->
                socket.broadcast = true
                socket.soTimeout = 400
                val query = QUERY.toByteArray()
                val end = System.currentTimeMillis() + timeoutMs
                var nextAsk = 0L
                val buffer = ByteArray(2048)
                while (System.currentTimeMillis() < end) {
                    if (System.currentTimeMillis() >= nextAsk) { // Wi-Fi can drop a broadcast: ask again every second
                        for (target in targets()) try { socket.send(DatagramPacket(query, query.size, target, port)) } catch (e: java.io.IOException) { }
                        nextAsk = System.currentTimeMillis() + 1000
                    }
                    val packet = DatagramPacket(buffer, buffer.size)
                    try { socket.receive(packet) } catch (e: SocketTimeoutException) { continue }
                    val o = try { JSONObject(String(packet.data, 0, packet.length)) } catch (e: Exception) { continue }
                    if (o.optString("app") != "SyncSamurai") continue
                    val pc = Pc(o.optString("name"), "${packet.address.hostAddress}:${o.optInt("port", port)}", o.optString("fingerprint"))
                    found.putIfAbsent(pc.fingerprint, pc)
                    if (wanted != null && pc.fingerprint.equals(wanted, ignoreCase = true)) break
                }
            }
        } catch (e: java.io.IOException) {
            // No network: nothing found.
        }
        return found.values.toList()
    }

    private fun targets(): List<InetAddress> {
        val all = mutableListOf(InetAddress.getByName("255.255.255.255"))
        try {
            for (nic in NetworkInterface.getNetworkInterfaces()) {
                if (!nic.isUp || nic.isLoopback) continue
                nic.interfaceAddresses.mapNotNullTo(all) { it.broadcast }
            }
        } catch (e: Exception) { }
        return all.distinct()
    }

    /**
     * A connection to the paired PC. If it no longer answers at the saved address, looks for it on the network by its
     * certificate and remembers the new address. The certificate stays pinned, so another computer can't take its place.
     */
    fun connect(context: Context, cfg: Config, token: String): Api {
        val saved = Api(cfg.server, cfg.fingerprint, token)
        val problem = try { saved.info(); return saved } catch (e: ServerException) { if (e.status != 0) throw e; e }
        val port = cfg.server.substringAfterLast(':').toIntOrNull() ?: Api.DEFAULT_PORT
        val pc = find(port, wanted = cfg.fingerprint).firstOrNull { it.fingerprint.equals(cfg.fingerprint, ignoreCase = true) } ?: throw problem
        val moved = Api(pc.address, cfg.fingerprint, token)
        moved.info()
        Backup.log(context, "Found ${cfg.serverName} at its new address ${pc.address}")
        cfg.server = Api.normalize(pc.address)
        return moved
    }
}
