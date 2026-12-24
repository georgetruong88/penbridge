import AVFoundation

/// Renders Annex-B H.264 access units via AVSampleBufferDisplayLayer
/// (hardware decode, display-immediately — the lowest-latency path on iPadOS).
final class H264Renderer {
    let layer = AVSampleBufferDisplayLayer()
    var onError: (() -> Void)?
    private var formatDesc: CMVideoFormatDescription?

    init() { layer.videoGravity = .resizeAspect }

    func feed(_ au: Data, isKey: Bool) {
        let bytes = [UInt8](au)
        var nals: [[UInt8]] = []
        var start = -1, i = 0
        while i + 3 < bytes.count {
            if bytes[i] == 0, bytes[i+1] == 0,
               bytes[i+2] == 1 || (bytes[i+2] == 0 && i + 4 < bytes.count && bytes[i+3] == 1) {
                let sc = bytes[i+2] == 1 ? 3 : 4
                if start >= 0 { nals.append(Array(bytes[start..<i])) }
                start = i + sc
                i = start
            } else { i += 1 }
        }
        if start >= 0, start < bytes.count { nals.append(Array(bytes[start...])) }

        var sps: [UInt8]?, pps: [UInt8]?
        var slices: [[UInt8]] = []
        for nal in nals where !nal.isEmpty {
            switch nal[0] & 0x1F {
            case 7: sps = nal
            case 8: pps = nal
            case 1, 5: slices.append(nal)
            default: break
            }
        }

        if let sps, let pps {
            sps.withUnsafeBufferPointer { sp in
                pps.withUnsafeBufferPointer { pp in
                    let params = [sp.baseAddress!, pp.baseAddress!]
                    let sizes = [sps.count, pps.count]
                    var fd: CMVideoFormatDescription?
                    if CMVideoFormatDescriptionCreateFromH264ParameterSets(
                        allocator: nil, parameterSetCount: 2,
                        parameterSetPointers: params, parameterSetSizes: sizes,
                        nalUnitHeaderLength: 4, formatDescriptionOut: &fd) == noErr, let fd {
                        formatDesc = fd
                    }
                }
            }
        }
        guard let formatDesc, !slices.isEmpty else { return }

        // Annex-B -> AVCC (4-byte big-endian length prefixes)
        var avcc = [UInt8]()
        for s in slices {
            let n = UInt32(s.count).bigEndian
            withUnsafeBytes(of: n) { avcc.append(contentsOf: $0) }
            avcc.append(contentsOf: s)
        }

        var block: CMBlockBuffer?
        guard CMBlockBufferCreateWithMemoryBlock(
            allocator: kCFAllocatorDefault, memoryBlock: nil, blockLength: avcc.count,
            blockAllocator: nil, customBlockSource: nil, offsetToData: 0,
            dataLength: avcc.count, flags: kCMBlockBufferAssureMemoryNowFlag,
            blockBufferOut: &block) == noErr, let block else { return }
        _ = avcc.withUnsafeBufferPointer {
            CMBlockBufferReplaceDataBytes(with: $0.baseAddress!, blockBuffer: block,
                                          offsetIntoDestination: 0, dataLength: avcc.count)
        }

        var sample: CMSampleBuffer?
        var sizes = [avcc.count]
        guard CMSampleBufferCreateReady(
            allocator: kCFAllocatorDefault, dataBuffer: block,
            formatDescription: formatDesc, sampleCount: 1,
            sampleTimingEntryCount: 0, sampleTimingArray: nil,
            sampleSizeEntryCount: 1, sampleSizeArray: &sizes,
            sampleBufferOut: &sample) == noErr, let sample else { return }

        if let atts = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: true) {
            let dict = unsafeBitCast(CFArrayGetValueAtIndex(atts, 0), to: CFMutableDictionary.self)
            CFDictionarySetValue(dict,
                Unmanaged.passUnretained(kCMSampleAttachmentKey_DisplayImmediately).toOpaque(),
                Unmanaged.passUnretained(kCFBooleanTrue).toOpaque())
        }

        if layer.status == .failed { layer.flush(); onError?(); return }
        layer.enqueue(sample)
    }

    func reset() { formatDesc = nil; layer.flush() }
}
