#pragma once

#import <AVFoundation/AVFoundation.h>

NS_ASSUME_NONNULL_BEGIN

// AVAssetWriter raises an NSException for settings it cannot take, which Swift cannot catch.
// Nil when the writer does not take the settings; failureReason is set when it raised.
FOUNDATION_EXPORT AVAssetWriterInput *_Nullable BeutlAVFCreateWriterInput(
    AVAssetWriter *writer,
    AVMediaType mediaType,
    NSDictionary<NSString *, id> *outputSettings,
    NSString *_Nullable __autoreleasing *_Nonnull failureReason);

NS_ASSUME_NONNULL_END
