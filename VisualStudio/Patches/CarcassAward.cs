namespace StackManager.Patches
{
	/// <summary>
	/// Holds the state of an award that is handing meat out right now.
	/// </summary>
	/// <remarks>
	/// A postfix does not run when the method it belongs to throws, so the depth is also stamped with the frame it
	/// was opened in: a span that never closed is dropped the moment the game moves to another frame, instead of
	/// leaving every later item of that frame out of its stack.
	/// </remarks>
	internal static class CarcassAward
	{
		private static int s_Depth;
		private static int s_Frame = -1;

		internal static bool InProgress
		{
			get
			{
				if (s_Depth <= 0) return false;

				if (Time.frameCount != s_Frame)
				{
					s_Depth = 0;
					return false;
				}

				return true;
			}
		}

		internal static void Enter()
		{
			s_Depth++;
			s_Frame = Time.frameCount;
		}

		internal static void Leave()
		{
			if (s_Depth > 0) s_Depth--;
		}
	}
}
