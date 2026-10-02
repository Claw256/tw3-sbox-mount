namespace Tw3.Audio;

/// <summary>Folds multichannel PCM down to stereo (the engine's PCM loader documents mono and stereo only).</summary>
public static class Downmix
{
	const float Centre = 0.7071f;

	/// <summary>
	/// Input channel orders (WAV order, as <see cref="WwiseOpus"/> outputs): 3 = FL FR FC; 4 = FL FR BL BR;
	/// 6 = FL FR FC LFE BL BR. The LFE channel is dropped. The mix is scaled so a full-scale signal in every
	/// contributing channel doesn't overflow (centre and rears at -3 dB, then an overall 1/2.4).
	/// </summary>
	public static short[] ToStereo( short[] samples, int channels )
	{
		// Mono and stereo go to the engine as they are.
		if ( channels <= 2 )
			return samples;

		var frames = samples.Length / channels;
		var output = new short[frames * 2];

		for ( var i = 0; i < frames; i++ )
		{
			var f = i * channels;
			float l = samples[f], r = samples[f + 1];

			switch ( channels )
			{
				case 3:
					l += samples[f + 2] * Centre;
					r += samples[f + 2] * Centre;
					break;
				case 4:
					l += samples[f + 2] * Centre;
					r += samples[f + 3] * Centre;
					break;
				case 6:
					l += samples[f + 2] * Centre + samples[f + 4] * Centre;
					r += samples[f + 2] * Centre + samples[f + 5] * Centre;
					break;
				default:
					throw new NotSupportedException( $"Can't downmix {channels} channels" );
			}

			var scale = channels == 3 ? 1f / 1.7071f : channels == 4 ? 1f / 1.7071f : 1f / 2.4142f;
			output[i * 2] = (short)Math.Clamp( l * scale, short.MinValue, short.MaxValue );
			output[i * 2 + 1] = (short)Math.Clamp( r * scale, short.MinValue, short.MaxValue );
		}

		return output;
	}
}
