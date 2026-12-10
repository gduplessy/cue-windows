import Foundation
import Synchronization

/// Real-time audio-thread-safe Single-Producer Single-Consumer (SPSC) ring buffer for Float32 PCM samples.
/// Safe to write inside a Core Audio `AudioDeviceIOProc` without allocating or taking locks.
public final class LockFreeAudioRingBuffer: @unchecked Sendable {
    public static let minCapacity = 1024
    public static let maxCapacity = 1 << 24 // 16,777,216 samples (~64 MB)

    private let buffer: UnsafeMutablePointer<Float>
    public let capacity: Int
    private let mask: UInt64
    private let writeIndex = Atomic<UInt64>(0)
    private let readIndex = Atomic<UInt64>(0)

    /// Creates a ring buffer whose capacity is rounded up to the next power of two,
    /// clamped to `[minCapacity, maxCapacity]` to prevent integer overflow or runaway allocation.
    public init(minimumCapacity: Int) {
        let clamped = min(max(Self.minCapacity, minimumCapacity), Self.maxCapacity)
        var size = Self.minCapacity
        while size < clamped {
            size <<= 1
        }
        self.capacity = size
        self.mask = UInt64(size - 1)
        self.buffer = UnsafeMutablePointer<Float>.allocate(capacity: size)
        self.buffer.initialize(repeating: 0, count: size)
    }

    deinit {
        buffer.deinitialize(count: capacity)
        buffer.deallocate()
    }

    /// Number of samples currently buffered and ready for reading, clamped to `0...capacity`.
    public var availableToRead: Int {
        // Load readIndex before writeIndex so `w &- r` never underflows even under concurrent reads.
        let r = readIndex.load(ordering: .acquiring)
        let w = writeIndex.load(ordering: .acquiring)
        let available = w &- r
        return Int(min(UInt64(capacity), available))
    }

    /// Approximate free capacity available for writing, clamped to `0...capacity`.
    public var availableToWrite: Int {
        capacity - availableToRead
    }

    /// Writes up to `count` Float32 samples. Returns the number of samples actually written.
    /// Real-time safe: no allocations, no locks, overflow-free modular arithmetic.
    @discardableResult
    public func write(_ source: UnsafePointer<Float>, count: Int) -> Int {
        guard count > 0 else { return 0 }
        let w = writeIndex.load(ordering: .relaxed)
        let r = readIndex.load(ordering: .acquiring)
        let used = w &- r
        let cap64 = UInt64(capacity)
        let freeSpace = used >= cap64 ? 0 : Int(cap64 - used)
        let toWrite = min(count, freeSpace)
        guard toWrite > 0 else { return 0 }

        let start = Int(w & mask)
        let firstPart = min(toWrite, capacity - start)
        buffer.advanced(by: start).update(from: source, count: firstPart)
        let remaining = toWrite - firstPart
        if remaining > 0 {
            buffer.update(from: source.advanced(by: firstPart), count: remaining)
        }

        writeIndex.store(w &+ UInt64(toWrite), ordering: .releasing)
        return toWrite
    }

    /// Reads up to `maxCount` Float32 samples into `destination`. Returns samples read.
    @discardableResult
    public func read(into destination: UnsafeMutablePointer<Float>, maxCount: Int) -> Int {
        guard maxCount > 0 else { return 0 }
        let r = readIndex.load(ordering: .relaxed)
        let w = writeIndex.load(ordering: .acquiring)
        let available = Int(min(UInt64(capacity), w &- r))
        let toRead = min(maxCount, available)
        guard toRead > 0 else { return 0 }

        let start = Int(r & mask)
        let firstPart = min(toRead, capacity - start)
        destination.update(from: buffer.advanced(by: start), count: firstPart)
        let remaining = toRead - firstPart
        if remaining > 0 {
            destination.advanced(by: firstPart).update(from: buffer, count: remaining)
        }

        readIndex.store(r &+ UInt64(toRead), ordering: .releasing)
        return toRead
    }

    /// Drops all unread samples by advancing the consumer read cursor to the latest write position.
    /// Safe to invoke from the consumer side or when quiescent without racing the producer's write cursor.
    public func clear() {
        let w = writeIndex.load(ordering: .acquiring)
        readIndex.store(w, ordering: .releasing)
    }

    /// Alias for `clear()` providing SPSC-safe reset semantics.
    public func reset() {
        clear()
    }
}
